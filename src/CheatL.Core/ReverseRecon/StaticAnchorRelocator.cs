// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;

namespace CheatL.Core.ReverseRecon;

/// <summary>
/// Cross-update static anchor relocator (strictly read-only, zero execution).
/// Combines three progressive strategies to survive game updates:
/// 1. Direct wildcard AOB scan in executable sections (with x64 .pdata enclosing function bounds);
/// 2. String-to-code Xref fallback + automatic fresh unique wildcard AOB regeneration;
/// 3. Managed ECMA-335 type/method verification via ICSharpCode.Decompiler when native code shifted.
/// </summary>
public static class StaticAnchorRelocator
{
    public static StaticAnchorRelocationResult Relocate(
        string executablePath,
        string? resolvedModulePath,
        string? oldAobPattern = null,
        string? anchorString = null,
        string? managedType = null,
        string? managedMethod = null,
        int maxCandidates = 5,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        maxCandidates = Math.Clamp(maxCandidates, 1, 10);
        string targetPe = !string.IsNullOrWhiteSpace(resolvedModulePath) ? resolvedModulePath : executablePath;
        string moduleName = Path.GetFileName(targetPe ?? "");

        bool hasAob = !string.IsNullOrWhiteSpace(oldAobPattern);
        bool hasString = !string.IsNullOrWhiteSpace(anchorString);
        bool hasManaged = !string.IsNullOrWhiteSpace(managedType);

        if (!hasAob && !hasString && !hasManaged)
        {
            return new StaticAnchorRelocationResult(false, "none", moduleName, 0, [], sw.ElapsedMilliseconds,
                "请至少提供 old_aob、anchor_string 或 managed_type 之一用于重定位。");
        }

        var candidates = new List<StaticAnchorCandidate>(maxCandidates);
        string strategyUsed = "none";

        // Strategy 1: Direct wildcard AOB scan against executable PE sections
        if (hasAob && !string.IsNullOrWhiteSpace(targetPe) && File.Exists(targetPe))
        {
            var hits = PeStaticReconInspector.FindWildcardAobMatches(targetPe, oldAobPattern!, maxCandidates + 1, ct);
            if (hits.Count == 1)
            {
                var h = hits[0];
                candidates.Add(new StaticAnchorCandidate(
                    "aob_exact_unique",
                    moduleName,
                    h.Rva,
                    h.FunctionStartRva,
                    h.FunctionEndRva,
                    oldAobPattern!.Trim(),
                    AobIsUnique: true,
                    Evidence: $"原通配 AOB 在 {moduleName} 可执行段内唯一命中 +0x{h.Rva:X}。"));
                return new StaticAnchorRelocationResult(true, "aob_exact_unique", moduleName, 1, candidates, sw.ElapsedMilliseconds,
                    "原通配 AOB 在新版本模块中仍保持 1/1 唯一命中，无需重建特征码。");
            }
            if (hits.Count > 1)
            {
                strategyUsed = "aob_ambiguous";
                foreach (var h in hits.Take(maxCandidates))
                {
                    var fresh = PeStaticReconInspector.GenerateWildcardAob(targetPe, h.Rva, minBytes: 14, maxBytes: 36, ct);
                    candidates.Add(new StaticAnchorCandidate(
                        "aob_ambiguous",
                        moduleName,
                        h.Rva,
                        h.FunctionStartRva ?? fresh.FunctionStartRva,
                        h.FunctionEndRva ?? fresh.FunctionEndRva,
                        fresh.Ok ? fresh.Pattern : null,
                        fresh.IsUnique,
                        $"原 AOB 命中多处（{hits.Count}+）；已尝试在 +0x{h.Rva:X} 扩展生成更长通配签名。"));
                }
            }
        }

        // Strategy 2: String Xref fallback + automatic fresh wildcard AOB regeneration
        if (hasString && (candidates.Count == 0 || strategyUsed == "aob_ambiguous")
            && !string.IsNullOrWhiteSpace(targetPe) && File.Exists(targetPe))
        {
            var xref = PeStaticReconInspector.FindStringCodeXrefs(targetPe, anchorString!, maxHits: maxCandidates, contextRadius: 4, ct);
            if (xref.Hits.Count > 0)
            {
                var xrefCandidates = new List<StaticAnchorCandidate>(xref.Hits.Count);
                foreach (var h in xref.Hits.Take(maxCandidates))
                {
                    var fresh = PeStaticReconInspector.GenerateWildcardAob(targetPe, h.CodeRva, minBytes: 12, maxBytes: 32, ct);
                    xrefCandidates.Add(new StaticAnchorCandidate(
                        "string_xref_relocated",
                        moduleName,
                        h.CodeRva,
                        h.FunctionStartRva ?? fresh.FunctionStartRva,
                        h.FunctionEndRva ?? fresh.FunctionEndRva,
                        fresh.Ok ? fresh.Pattern : null,
                        fresh.IsUnique,
                        $"通过锚点字符串 \"{h.MatchedString}\" 反查到 {h.LocationLabel}" + (fresh.Ok && fresh.IsUnique ? "，已生成新版本唯一通配 AOB。" : "。")));
                }
                if (candidates.Count == 0)
                {
                    candidates.AddRange(xrefCandidates);
                    strategyUsed = "string_xref_relocated";
                }
                else
                {
                    // Narrow ambiguous AOB candidates by intersecting enclosing function bounds with string xref hits
                    var xrefFuncs = xref.Hits
                        .Where(h => h.FunctionStartRva.HasValue)
                        .Select(h => h.FunctionStartRva!.Value)
                        .ToHashSet();
                    var intersected = candidates.Where(c => c.FunctionStartRva.HasValue && xrefFuncs.Contains(c.FunctionStartRva.Value)).ToList();
                    if (intersected.Count > 0)
                    {
                        candidates = intersected;
                        strategyUsed = intersected.Count == 1
                            ? "aob_narrowed_by_string_xref"
                            : "aob_narrowed_ambiguous";
                    }
                    else
                    {
                        // AOB hits and string Xref hits lie in disjoint functions — fail closed as conflict instead of merging unrelated sites.
                        candidates = xrefCandidates.Take(maxCandidates).ToList();
                        strategyUsed = "aob_string_xref_conflict";
                    }
                }
            }
        }

        // Strategy 3: Managed type / method static verification
        if (hasManaged && candidates.Count == 0 && !string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath))
        {
            var decomp = ManagedMethodDecompiler.Decompile(executablePath, managedType!, managedMethod, maxChars: 2048, ct: ct);
            if (decomp.Ok)
            {
                strategyUsed = "managed_symbol_verified";
                candidates.Add(new StaticAnchorCandidate(
                    "managed_symbol_verified",
                    Path.GetFileName(decomp.AssemblyRelativePath),
                    0,
                    null,
                    null,
                    null,
                    AobIsUnique: true,
                    Evidence: $"托管符号 {decomp.ResolvedTypeName}{(string.IsNullOrEmpty(decomp.ResolvedMethodName) ? "" : "." + decomp.ResolvedMethodName)} 在 {decomp.AssemblyRelativePath} 中静态核验存在（{decomp.TotalLines} 行反编译源码）。"));
            }
        }

        if (candidates.Count == 0)
        {
            return new StaticAnchorRelocationResult(false, "not_found", moduleName, 0, [], sw.ElapsedMilliseconds,
                "未能在当前模块中通过提供的 AOB、锚点字符串或托管符号完成重定位；建议补充特征字符串或先用 ttc_search_static_symbols 检索新符号名。");
        }

        bool unambiguous = candidates.Count == 1 && strategyUsed is not ("aob_ambiguous" or "aob_narrowed_ambiguous" or "aob_string_xref_conflict");
        if (!unambiguous && strategyUsed == "string_xref_relocated")
            strategyUsed = "string_xref_ambiguous";

        string note = strategyUsed switch
        {
            "string_xref_relocated" => "旧 AOB 失效或未提供，已通过锚点字符串交叉引用唯一重定位并重新生成通配 AOB。",
            "string_xref_ambiguous" => $"锚点字符串交叉引用命中多处（{candidates.Count} 处），安全拒判唯一重定位，请人工或补充更精确锚点消歧。",
            "aob_narrowed_by_string_xref" => "多处 AOB 候选已通过锚点字符串所在函数边界唯一缩窄。",
            "aob_narrowed_ambiguous" => $"AOB 与字符串交叉缩窄后仍余 {candidates.Count} 处候选，安全拒判唯一重定位。",
            "aob_string_xref_conflict" => "AOB 多处命中与锚点字符串交叉引用位于互不相交的函数，存在冲突，安全拒判重定位（仅返回字符串候选作诊断参考）。",
            "aob_ambiguous" => $"旧 AOB 在当前模块命中多处（{candidates.Count} 处），安全拒判唯一重定位；建议补充 anchor_string 进一步消歧。",
            "managed_symbol_verified" => "已确认托管类型/方法在当前版本程序集中仍然存在，可直接走托管反射或按需反编译。",
            _ => "静态重定位完成。"
        };

        return new StaticAnchorRelocationResult(unambiguous, strategyUsed, moduleName, candidates.Count, candidates, sw.ElapsedMilliseconds, note);
    }
}
