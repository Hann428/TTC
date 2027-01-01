// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Text.Json;
using CheatL.Core;
using CheatL.Core.ReverseRecon;

namespace CheatL.Desktop;

public partial class MainWindow
{
    readonly ReadOnlyToolBudget readOnlyToolBudget = new(TimeProvider.System);

    // One slot per window. Returning a timeout must not free a slot still doing blocking I/O.
    sealed class ReadOnlyToolBudget(TimeProvider clock)
    {
        static readonly TimeSpan Limit = TimeSpan.FromSeconds(4);
        int occupied;

        public async Task<string> RunAsync(Func<CancellationToken, Task<string>> read,
            string timeoutResult, CancellationToken caller)
        {
            caller.ThrowIfCancellationRequested();
            long start = clock.GetTimestamp();
            if (Interlocked.CompareExchange(ref occupied, 1, 0) != 0)
                return """{"ok":false,"error":"read_only_tool_busy"}""";

            using var deadline = new CancellationTokenSource(Limit, clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, deadline.Token);
            var token = linked.Token;
            var work = Task.Run(async () =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    return await read(token).ConfigureAwait(false);
                }
                finally { Volatile.Write(ref occupied, 0); }
            });
            try
            {
                string result = await work.WaitAsync(token).ConfigureAwait(false);
                caller.ThrowIfCancellationRequested();
                return deadline.IsCancellationRequested || clock.GetElapsedTime(start) >= Limit
                    ? timeoutResult : result;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // A late fault belongs to the retired request. Never publish it in another turn.
                _ = work.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                caller.ThrowIfCancellationRequested();
                return timeoutResult;
            }
        }
    }

    void RegisterStaticReverseReconTools()
    {
        void Register(string name, string timeoutResult, Func<string, CancellationToken, Task<string>> read) =>
            assistantToolDispatcher.RegisterReadOnlyHandler(name, (args, caller) =>
                readOnlyToolBudget.RunAsync(token => read(args, token), timeoutResult, caller));

        async Task<(string? ExePath, IReadOnlyList<ModuleInfo>? Modules)> CaptureActiveGameTargetAsync(CancellationToken ct)
        {
            return await Dispatcher.InvokeAsync(() =>
            {
                if (scanner is { Memory.IsAlive: true } active && !string.IsNullOrWhiteSpace(active.Memory.ExecutablePath))
                    return (active.Memory.ExecutablePath, active.Memory.Modules);
                if (connectionInspection?.Source is { } src && !string.IsNullOrWhiteSpace(src.ExecutablePath))
                    return (src.ExecutablePath, src.Modules);
                return ((string?)null, (IReadOnlyList<ModuleInfo>?)null);
            }, System.Windows.Threading.DispatcherPriority.Normal, ct).Task;
        }

        Register("ttc_inspect_game_capabilities",
            JsonSerializer.Serialize(new { available = false, error = "capability_inspection_timeout" }), async (_, ct) =>
        {
            var (exePath, modules) = await CaptureActiveGameTargetAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(exePath))
                return JsonSerializer.Serialize(new { available = false, error = "no_game_executable_connected" });

            var report = await staticReverseInspector.InspectCapabilitiesAsync(exePath, modules, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                available = true,
                evidence_source = "static:reverse_recon",
                game_root = report.GameRootAlias,
                executable = report.ExecutableName,
                arch = report.Arch,
                engine_family = report.EngineFamily,
                sub_engine = report.SubEngineOrVersion,
                embedded_vms = report.EmbeddedScriptVms,
                protections = report.Protections.Take(12).Select(p => new
                {
                    category = p.Category,
                    product = p.Product,
                    severity = p.Severity.ToString(),
                    evidence = p.Evidence,
                    impact = p.ImpactOnTtc
                }).ToArray(),
                numeric_hints = report.NumericHints.Take(8).Select(h => new
                {
                    suggested_type = h.SuggestedType,
                    scale_factor = h.ScaleFactor,
                    reason = h.Reason
                }).ToArray(),
                available_packs = report.AvailablePackProviders,
                data_table_formats = report.DetectedDataTableFormats,
                save_formats = report.DetectedSaveFormats,
                recommended_routes = report.RecommendedRoutes,
                limitations = report.CapabilityLimitations.Take(8).ToArray(),
                elapsed_ms = report.ElapsedMs
            });
        });

        Register("ttc_list_pack_entries",
            JsonSerializer.Serialize(new { count = 0, error = "pack_listing_timeout" }), async (argsJson, ct) =>
        {
            var (exePath, _) = await CaptureActiveGameTargetAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(exePath))
                return JsonSerializer.Serialize(new { count = 0, error = "no_game_executable_connected" });

            string query = ExtractJsonStringArg(argsJson, "query");
            string ext = ExtractJsonStringArg(argsJson, "ext");
            int limit = Math.Clamp(ExtractJsonIntArg(argsJson, "limit", 30), 1, 50);

            var listing = await staticReverseInspector.ListPackEntriesAsync(exePath, query, ext, limit, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                evidence_source = "static:game_packs",
                game_root = listing.GameRootAlias,
                query = listing.Query,
                active_providers = listing.ActiveProviders,
                total_matched = listing.TotalMatched,
                truncated = listing.Truncated,
                entries = listing.Entries.Select(e => new
                {
                    pack = e.PackRelativePath,
                    entry = e.EntryPath,
                    bytes = e.UncompressedBytes,
                    format = e.Format,
                    provider = e.ProviderId
                }).ToArray(),
                note = listing.Note
            });
        });

        Register("ttc_read_pack_entry",
            JsonSerializer.Serialize(new { ok = false, error = "pack_read_timeout" }), async (argsJson, ct) =>
        {
            var (exePath, _) = await CaptureActiveGameTargetAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(exePath))
                return JsonSerializer.Serialize(new { ok = false, error = "no_game_executable_connected" });

            string pack = ExtractJsonStringArg(argsJson, "pack");
            string entry = ExtractJsonStringArg(argsJson, "entry");
            int offset = Math.Clamp(ExtractJsonIntArg(argsJson, "offset", 0), 0, CheatL.Core.GamePacks.GamePackIndexBudget.Default.MaxEntryBytes);
            int maxBytes = Math.Clamp(ExtractJsonIntArg(argsJson, "max_bytes", 4096), 64, StaticReverseInspector.MaxSliceBytes);

            var slice = await staticReverseInspector.ReadPackEntrySliceAsync(exePath, pack, entry, offset, maxBytes, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                ok = string.IsNullOrEmpty(slice.Note) || slice.ReturnedBytes > 0,
                evidence_source = "static:pack_entry",
                pack = slice.PackRelativePath,
                entry = slice.EntryPath,
                offset = slice.OffsetBytes,
                returned_bytes = slice.ReturnedBytes,
                eof = slice.EndOfEntry,
                next_offset = slice.EndOfEntry ? (int?)null : slice.OffsetBytes + slice.ReturnedBytes,
                content = slice.Content,
                note = slice.Note
            });
        });

        Register("ttc_search_static_symbols",
            JsonSerializer.Serialize(new { count = 0, error = "symbol_search_timeout" }), async (argsJson, ct) =>
        {
            var (exePath, _) = await CaptureActiveGameTargetAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(exePath))
                return JsonSerializer.Serialize(new { count = 0, error = "no_game_executable_connected" });

            string query = ExtractJsonStringArg(argsJson, "query");
            string scope = ExtractJsonStringArg(argsJson, "scope");
            if (string.IsNullOrWhiteSpace(scope)) scope = "all";
            int limit = Math.Clamp(ExtractJsonIntArg(argsJson, "limit", 30), 1, 40);

            var res = await staticReverseInspector.SearchSymbolsAsync(exePath, query, scope, limit, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                evidence_source = "static:symbol_search",
                query = res.Query,
                scope = res.Scope,
                scanned_sources = res.TotalScannedSources,
                count = res.Matches.Count,
                truncated = res.Truncated,
                matches = res.Matches.Select(m => new
                {
                    name = m.Name,
                    kind = m.Kind,
                    owner = m.OwnerOrScope,
                    source = m.Source,
                    detail = m.Detail
                }).ToArray(),
                note = res.Note
            });
        });

        Register("ttc_inspect_binary_structure",
            JsonSerializer.Serialize(new { ok = false, error = "binary_structure_timeout" }), async (argsJson, ct) =>
        {
            var (exePath, _) = await CaptureActiveGameTargetAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(exePath))
                return JsonSerializer.Serialize(new { ok = false, error = "no_game_executable_connected" });

            string module = ExtractJsonStringArg(argsJson, "module");
            var bin = await staticReverseInspector.InspectBinaryStructureAsync(exePath, module, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                ok = bin.Sections.Count > 0,
                evidence_source = "static:pe_structure",
                module = bin.ModuleName,
                arch = bin.Arch,
                image_base = $"0x{bin.ImageBase:X}",
                compiler = bin.CompilerHint,
                pdb_file = bin.PdbFileName,
                sections = bin.Sections.Take(20).Select(s => new
                {
                    name = s.Name,
                    rva = $"0x{s.VirtualAddress:X}",
                    vsize = s.VirtualSize,
                    raw_size = s.RawSize,
                    exec = s.IsExecutable,
                    write = s.IsWritable,
                    entropy = s.ShannonEntropy
                }).ToArray(),
                graphics_imports = bin.GraphicsImports,
                script_vm_imports = bin.ScriptVmImports,
                anticheat_imports = bin.AntiCheatImports,
                compression_imports = bin.CompressionImports,
                embedded_vms = bin.EmbeddedVmMarkers,
                msvc_rtti_sample = bin.MsvcRttiClasses.Take(32).ToArray(),
                itanium_rtti_sample = bin.ItaniumRttiClasses.Take(32).ToArray(),
                exports_sample = bin.ExportedSymbols.Take(32).ToArray(),
                protections = bin.BinaryProtections.Select(p => new { p.Category, p.Product, severity = p.Severity.ToString(), p.Evidence }).ToArray(),
                note = bin.LimitationNote
            });
        });

        Register("ttc_find_string_xrefs",
            JsonSerializer.Serialize(new { count = 0, error = "string_xref_timeout" }), async (argsJson, ct) =>
        {
            var (exePath, _) = await CaptureActiveGameTargetAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(exePath))
                return JsonSerializer.Serialize(new { count = 0, error = "no_game_executable_connected" });

            string query = ExtractJsonStringArg(argsJson, "query");
            string module = ExtractJsonStringArg(argsJson, "module");
            int limit = Math.Clamp(ExtractJsonIntArg(argsJson, "limit", 5), 1, 8);

            var xref = await staticReverseInspector.FindStringCodeXrefsAsync(exePath, query, module, limit, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                evidence_source = "static:pe_string_xref",
                module = xref.ModuleName,
                query = xref.Query,
                matched_strings = xref.MatchedStringCount,
                count = xref.Hits.Count,
                truncated = xref.Truncated,
                elapsed_ms = xref.ElapsedMs,
                hits = xref.Hits.Select(h => new
                {
                    matched_string = h.MatchedString,
                    string_va = $"0x{h.StringVa:X}",
                    location = h.LocationLabel,
                    code_rva = $"0x{h.CodeRva:X}",
                    func_start_rva = h.FunctionStartRva is ulong fs ? $"0x{fs:X}" : null,
                    func_end_rva = h.FunctionEndRva is ulong fe ? $"0x{fe:X}" : null,
                    caller_rvas = h.CallerRvas?.Select(c => $"0x{c:X}").ToArray(),
                    disasm = h.DisassemblyLines
                }).ToArray(),
                note = xref.Note
            });
        });

        Register("ttc_decompile_managed_method",
            JsonSerializer.Serialize(new { ok = false, error = "managed_decompile_timeout" }), async (argsJson, ct) =>
        {
            var (exePath, _) = await CaptureActiveGameTargetAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(exePath))
                return JsonSerializer.Serialize(new { ok = false, error = "no_game_executable_connected" });

            string typeName = ExtractJsonStringArg(argsJson, "type");
            if (string.IsNullOrWhiteSpace(typeName))
                typeName = ExtractJsonStringArg(argsJson, "type_name");
            string methodName = ExtractJsonStringArg(argsJson, "method");
            if (string.IsNullOrWhiteSpace(methodName))
                methodName = ExtractJsonStringArg(argsJson, "method_name");
            string assemblyName = ExtractJsonStringArg(argsJson, "assembly");
            int maxChars = Math.Clamp(ExtractJsonIntArg(argsJson, "max_chars", ManagedMethodDecompiler.DefaultMaxChars), 512, ManagedMethodDecompiler.MaxAllowedChars);

            var res = await staticReverseInspector.DecompileManagedMethodAsync(
                exePath,
                typeName,
                string.IsNullOrWhiteSpace(methodName) ? null : methodName,
                string.IsNullOrWhiteSpace(assemblyName) ? null : assemblyName,
                maxChars,
                ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                ok = res.Ok,
                evidence_source = "static:managed_decompiler",
                assembly = res.AssemblyRelativePath,
                type = res.ResolvedTypeName,
                method = res.ResolvedMethodName,
                is_il2cpp_native_aot = res.IsIl2CppNativeAot,
                available_methods = res.AvailableMethods,
                total_lines = res.TotalLines,
                truncated = res.Truncated,
                elapsed_ms = res.ElapsedMs,
                source = res.SourceCode,
                note = res.Note
            });
        });

        Register("ttc_generate_aob_signature",
            JsonSerializer.Serialize(new { ok = false, error = "aob_generation_timeout" }), async (argsJson, ct) =>
        {
            var (exePath, _) = await CaptureActiveGameTargetAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(exePath))
                return JsonSerializer.Serialize(new { ok = false, error = "no_game_executable_connected" });

            if (!TryParseRvaArgument(argsJson, out ulong targetRva) || targetRva == 0)
            {
                return JsonSerializer.Serialize(new { ok = false, error = "invalid_rva_argument" });
            }

            string module = ExtractJsonStringArg(argsJson, "module");
            int minBytes = Math.Clamp(ExtractJsonIntArg(argsJson, "min_bytes", 12), 6, 32);
            int maxBytes = Math.Clamp(ExtractJsonIntArg(argsJson, "max_bytes", 32), minBytes, 48);

            var res = await staticReverseInspector.GenerateWildcardAobAsync(
                exePath, targetRva, string.IsNullOrWhiteSpace(module) ? null : module, minBytes, maxBytes, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                ok = res.Ok,
                evidence_source = "static:pe_wildcard_aob",
                module = res.ModuleName,
                target_rva = $"0x{res.TargetRva:X}",
                pattern = res.Pattern,
                pattern_bytes = res.PatternBytes,
                match_count = res.MatchCount,
                is_unique = res.IsUnique,
                func_start_rva = res.FunctionStartRva is ulong fs ? $"0x{fs:X}" : null,
                func_end_rva = res.FunctionEndRva is ulong fe ? $"0x{fe:X}" : null,
                disasm = res.DisassemblyLines,
                note = res.Note
            });
        });

        Register("ttc_inspect_save_checksum",
            JsonSerializer.Serialize(new { ok = false, error = "save_checksum_timeout" }), async (argsJson, ct) =>
        {
            var (exePath, _) = await CaptureActiveGameTargetAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(exePath))
                return JsonSerializer.Serialize(new { ok = false, error = "no_game_executable_connected" });

            string requestedSave = ExtractJsonStringArg(argsJson, "save_path");
            string requestedCompare = ExtractJsonStringArg(argsJson, "compare_path");

            return await Task.Run(() =>
            {
                var discovered = CheatL.Core.SaveFiles.SaveFileLocator.FindForExecutable(exePath, cancellationToken: ct);
                if (discovered.Count == 0)
                    return JsonSerializer.Serialize(new { ok = false, error = "no_discovered_game_saves" });

                static (string? Path, bool Ambiguous) ResolveDiscovered(IReadOnlyList<string> candidates, string hint)
                {
                    if (string.IsNullOrWhiteSpace(hint)) return (null, false);
                    string trimmed = hint.Trim();
                    string? fullHint = null;
                    if (Path.IsPathRooted(trimmed))
                    {
                        try { fullHint = Path.GetFullPath(trimmed); }
                        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
                    }
                    foreach (string cand in candidates)
                    {
                        if (cand.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                            return (cand, false);
                        if (fullHint != null)
                        {
                            try
                            {
                                if (string.Equals(Path.GetFullPath(cand), fullHint, StringComparison.OrdinalIgnoreCase))
                                    return (cand, false);
                            }
                            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
                        }
                    }
                    var byName = candidates.Where(c => Path.GetFileName(c).Equals(trimmed, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (byName.Count == 1) return (byName[0], false);
                    if (byName.Count > 1) return (null, true);
                    return (null, false);
                }

                string? primary;
                if (string.IsNullOrWhiteSpace(requestedSave))
                {
                    primary = discovered[0];
                }
                else
                {
                    var (resolvedPrimary, primaryAmbiguous) = ResolveDiscovered(discovered, requestedSave);
                    if (primaryAmbiguous)
                        return JsonSerializer.Serialize(new { ok = false, error = "ambiguous_save_path" });
                    if (resolvedPrimary == null)
                        return JsonSerializer.Serialize(new { ok = false, error = "save_path_not_in_discovered_candidates" });
                    primary = resolvedPrimary;
                }

                string? secondary;
                if (string.IsNullOrWhiteSpace(requestedCompare))
                {
                    secondary = discovered.FirstOrDefault(c => !string.Equals(c, primary, StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    var (resolvedSecondary, secondaryAmbiguous) = ResolveDiscovered(discovered, requestedCompare);
                    if (secondaryAmbiguous)
                        return JsonSerializer.Serialize(new { ok = false, error = "ambiguous_compare_path" });
                    if (resolvedSecondary == null)
                        return JsonSerializer.Serialize(new { ok = false, error = "compare_path_not_in_discovered_candidates" });
                    if (string.Equals(resolvedSecondary, primary, StringComparison.OrdinalIgnoreCase))
                        return JsonSerializer.Serialize(new { ok = false, error = "compare_path_same_as_save_path" });
                    secondary = resolvedSecondary;
                }

                ct.ThrowIfCancellationRequested();
                var diag = StaticReverseInspector.InspectSaveChecksumFileWithPeerStatus(primary, secondary, out bool peerLoaded, ct);
                if (!string.IsNullOrWhiteSpace(requestedCompare) && !peerLoaded)
                    return JsonSerializer.Serialize(new { ok = false, error = "compare_file_unreadable_or_out_of_range" });
                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    evidence_source = "static:save_checksum",
                    save_file = Path.GetFileName(primary),
                    compared_with = peerLoaded && secondary != null ? Path.GetFileName(secondary) : null,
                    has_detected_checksum = diag.HasDetectedChecksum,
                    algorithm = diag.Algorithm,
                    offset_bytes = diag.OffsetBytes,
                    summary = diag.Summary
                });
            }, ct).ConfigureAwait(false);
        });

        Register("ttc_lookup_game_dictionary",
            JsonSerializer.Serialize(new { count = 0, error = "dictionary_lookup_timeout" }), async (argsJson, ct) =>
        {
            var (exePath, _) = await CaptureActiveGameTargetAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(exePath))
                return JsonSerializer.Serialize(new { count = 0, error = "no_game_executable_connected" });

            string query = ExtractJsonStringArg(argsJson, "query");
            string category = ExtractJsonStringArg(argsJson, "category");
            int limit = Math.Clamp(ExtractJsonIntArg(argsJson, "limit", 30), 1, 60);

            var res = await staticReverseInspector.LookupGameDictionaryAsync(exePath, query, category, limit, ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                evidence_source = "static:game_dictionary",
                query = res.Query,
                category = res.Category,
                total_matched = res.TotalMatched,
                truncated = res.Truncated,
                entries = res.Entries.Select(e => new
                {
                    category = e.Category,
                    key_or_id = e.KeyOrId,
                    name = e.DisplayName,
                    sample = e.SampleValue,
                    source = e.Source
                }).ToArray(),
                note = res.Note
            });
        });

        Register("ttc_relocate_static_anchor",
            JsonSerializer.Serialize(new { ok = false, error = "anchor_relocation_timeout" }), async (argsJson, ct) =>
        {
            var (exePath, _) = await CaptureActiveGameTargetAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(exePath))
                return JsonSerializer.Serialize(new { ok = false, error = "no_game_executable_connected" });

            string module = ExtractJsonStringArg(argsJson, "module");
            string oldAob = ExtractJsonStringArg(argsJson, "old_aob");
            if (string.IsNullOrWhiteSpace(oldAob))
                oldAob = ExtractJsonStringArg(argsJson, "aob");
            string anchorString = ExtractJsonStringArg(argsJson, "anchor_string");
            string managedType = ExtractJsonStringArg(argsJson, "managed_type");
            string managedMethod = ExtractJsonStringArg(argsJson, "managed_method");
            int limit = Math.Clamp(ExtractJsonIntArg(argsJson, "limit", 5), 1, 10);

            var res = await staticReverseInspector.RelocateStaticAnchorAsync(
                exePath,
                string.IsNullOrWhiteSpace(module) ? null : module,
                string.IsNullOrWhiteSpace(oldAob) ? null : oldAob,
                string.IsNullOrWhiteSpace(anchorString) ? null : anchorString,
                string.IsNullOrWhiteSpace(managedType) ? null : managedType,
                string.IsNullOrWhiteSpace(managedMethod) ? null : managedMethod,
                limit,
                ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                ok = res.Ok,
                evidence_source = "static:anchor_relocator",
                strategy = res.StrategyUsed,
                module = res.ModuleName,
                candidate_count = res.CandidateCount,
                elapsed_ms = res.ElapsedMs,
                candidates = res.Candidates.Select(c => new
                {
                    strategy = c.Strategy,
                    module = c.ModuleName,
                    rva = c.Rva > 0 ? $"0x{c.Rva:X}" : null,
                    func_start_rva = c.FunctionStartRva is ulong fs ? $"0x{fs:X}" : null,
                    func_end_rva = c.FunctionEndRva is ulong fe ? $"0x{fe:X}" : null,
                    fresh_wildcard_aob = c.FreshWildcardAob,
                    aob_is_unique = c.AobIsUnique,
                    evidence = c.Evidence
                }).ToArray(),
                note = res.Note
            });
        });
    }

    internal static bool TryParseRvaArgument(string argsJson, out ulong targetRva)
    {
        targetRva = 0;
        if (string.IsNullOrWhiteSpace(argsJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("rva", out var el))
                return false;
            if (el.ValueKind == JsonValueKind.Number)
                return el.TryGetUInt64(out targetRva);
            if (el.ValueKind == JsonValueKind.String)
            {
                string raw = (el.GetString() ?? "").Trim();
                if (raw.Length == 0) return false;
                if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    return ulong.TryParse(raw[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out targetRva);
                // Plain digits without 0x prefix parse as decimal; hex letters (a-f) parse as hex
                bool hasHexLetters = raw.Any(c => c is (>= 'a' and <= 'f') or (>= 'A' and <= 'F'));
                return hasHexLetters
                    ? ulong.TryParse(raw, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out targetRva)
                    : ulong.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out targetRva);
            }
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
