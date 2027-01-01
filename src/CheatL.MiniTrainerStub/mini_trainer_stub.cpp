// Cheat L Standalone Mini Trainer Native x64 Win32 Stub (Scheme A single-file + Scheme B portable probe bridge)
// Zero .NET dependency, statically linked CRT (/MT /O2 /W4 /WX), Per-Monitor V2 DPI-aware GDI+ minimalist tech UI,
// native FLiNG multi-site switch + chained-cave <input> relocation engine, 100% lossless byte restore on disable/exit.
#define UNICODE
#define _UNICODE
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <tlhelp32.h>
#include <commctrl.h>
#include <shellapi.h>
#include <dwmapi.h>
#include <objidl.h>
#include <algorithm>
#include <cctype>
#include <cerrno>
#include <climits>
#include <cstdint>
#include <cstring>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <string>
#include <vector>
#include <map>
#include <unordered_map>
#include <unordered_set>

namespace Gdiplus {
    using std::min;
    using std::max;
}
#pragma warning(push)
#pragma warning(disable: 4458)
#include <gdiplus.h>
#pragma warning(pop)

#pragma comment(lib, "user32.lib")
#pragma comment(lib, "gdi32.lib")
#pragma comment(lib, "gdiplus.lib")
#pragma comment(lib, "dwmapi.lib")
#pragma comment(lib, "comctl32.lib")
#pragma comment(lib, "shell32.lib")

namespace {

constexpr uint32_t kMagic = 0x544D4C43u; // "CLMT" little-endian
constexpr WORD kResourceSpecId = 101;
constexpr UINT_PTR kTimerTick = 1001;
constexpr int kCtrlEditBase = 4000;

// ---------------- Spec Data Structures ----------------

struct FlingAobVariant {
    std::string aobTemplate;
    std::string originalTemplate;
    std::string patchTemplate;
    int patchOffsetInAob = 0;
    bool isCodeCave = false;
    int subGroup = 0;
    int captureByteWidth = 1;
    std::string anchorCaveName;
    int anchorWindowBytes = 0;
    std::vector<uint64_t> placeholderPageBases;
};

struct FlingHelperPayload {
    int caveOffset = 0;
    std::vector<uint8_t> bytes;
};

struct FlingCaveNode {
    std::string caveName;
    std::string relocationParentCaveName;
    bool isOptionalSibling = false;
    std::vector<FlingAobVariant> variants;
    std::vector<FlingHelperPayload> helpers;
};

struct FlingCaveFamily {
    std::string familyRootName;
    std::string ownerCaveName;
    std::vector<FlingCaveNode> nodes;
};

struct AppliedSite {
    uint64_t siteAddr = 0;
    std::vector<uint8_t> originalBytes;
    uint64_t caveAddr = 0;
};

struct DeployedNamedCave {
    std::string caveName;
    AppliedSite site;
};

struct FlingChainBinding {
    int familyIndex = -1;
    int slotOffset = 0;
    std::string valueKind;
};

struct SpecEntry {
    std::string id;
    std::string name;
    std::string hotkeyLabel;
    std::string mainKeyLabel;
    int hotkeyVk = 0;
    int mainKeyVk = 0;
    bool mainKeyShift = false;
    std::string kind; // "aob_patch", "aob_cave", "pointer_scalar", "fling_multi_switch", "fling_cave_input", "engine_field", "third_party_switch", "third_party_cave_input"
    std::string moduleName;
    std::string aobPattern;
    int patchOffset = 0;
    std::vector<uint8_t> patchBytes;
    std::vector<uint8_t> caveBytes;
    int caveReturnRelOffset = -1;
    uint64_t staticOffset = 0;
    std::vector<int64_t> pointerOffsets;
    std::string valueKind; // "Int32", "Int64", "Float32", "Float64", "Int16", "UInt16", "Byte", "Bool"
    std::string targetValue;
    std::string engineFieldName;
    std::string engineFieldType;
    std::vector<FlingAobVariant> flingVariants;
    std::vector<int> caveFamilyIndices;
    std::vector<FlingChainBinding> caveChainBindings;
    int slotOffset = 0;

    // Runtime status
    bool active = false;
    bool hasError = false;
    std::string statusText;
    // Runtime active state for lossless restore
    uint64_t patchedAddr = 0;
    std::vector<uint8_t> originalBytes;
    uint64_t caveAddr = 0;
    std::vector<AppliedSite> appliedSites;
    std::string activeOwnerCaveKey;
    int activeSlotOffset = -1;
    std::vector<uint8_t> encodedScalar;
};

struct TrainerSpec {
    int formatVersion = 1;
    std::string mode; // "standalone_native" or "portable_probe"
    std::string gameTitle;
    std::string processName;
    std::string subtitle;
    std::vector<SpecEntry> entries;
    std::vector<FlingCaveFamily> caveFamilies;
};

// ---------------- Utilities ----------------

std::wstring Utf8ToWide(const std::string& s) {
    if (s.empty()) return L"";
    int n = MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), nullptr, 0);
    if (n <= 0) return L"";
    std::wstring out(static_cast<size_t>(n), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), out.data(), n);
    return out;
}

std::string WideToUtf8(const wchar_t* ws) {
    if (!ws || !*ws) return "";
    int n = WideCharToMultiByte(CP_UTF8, 0, ws, -1, nullptr, 0, nullptr, nullptr);
    if (n <= 1) return "";
    std::string out(static_cast<size_t>(n), '\0');
    int written = WideCharToMultiByte(CP_UTF8, 0, ws, -1, out.data(), n, nullptr, nullptr);
    if (written <= 1) return "";
    out.resize(static_cast<size_t>(written - 1));
    return out;
}

std::string ToLowerAscii(const std::string& s) {
    std::string out = s;
    for (char& c : out) {
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c + 32);
    }
    return out;
}

bool EqualsIgnoreCase(const std::string& a, const std::string& b) {
    if (a.size() != b.size()) return false;
    for (size_t i = 0; i < a.size(); ++i) {
        char ca = (a[i] >= 'A' && a[i] <= 'Z') ? static_cast<char>(a[i] + 32) : a[i];
        char cb = (b[i] >= 'A' && b[i] <= 'Z') ? static_cast<char>(b[i] + 32) : b[i];
        if (ca != cb) return false;
    }
    return true;
}

bool StartsWithIgnoreCase(const std::string& s, const std::string& prefix) {
    if (prefix.size() > s.size()) return false;
    for (size_t i = 0; i < prefix.size(); ++i) {
        char ca = (s[i] >= 'A' && s[i] <= 'Z') ? static_cast<char>(s[i] + 32) : s[i];
        char cb = (prefix[i] >= 'A' && prefix[i] <= 'Z') ? static_cast<char>(prefix[i] + 32) : prefix[i];
        if (ca != cb) return false;
    }
    return true;
}

uint32_t ComputeCrc32(const uint8_t* data, size_t len) {
    uint32_t crc = 0xFFFFFFFFu;
    for (size_t i = 0; i < len; ++i) {
        crc ^= data[i];
        for (int b = 0; b < 8; ++b) {
            uint32_t mask = -(static_cast<int32_t>(crc & 1u));
            crc = (crc >> 1) ^ (0xEDB88320u & mask);
        }
    }
    return ~crc;
}

bool ParseHexByte(char hi, char lo, uint8_t& out) {
    auto hex = [](char c) -> int {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return -1;
    };
    int h = hex(hi), l = hex(lo);
    if (h < 0 || l < 0) return false;
    out = static_cast<uint8_t>((h << 4) | l);
    return true;
}

std::vector<uint8_t> HexStringToBytes(const std::string& s) {
    std::vector<uint8_t> out;
    size_t i = 0;
    while (i < s.size()) {
        while (i < s.size() && (s[i] == ' ' || s[i] == ',' || s[i] == '\t' || s[i] == '-')) ++i;
        if (i + 1 >= s.size()) break;
        uint8_t b = 0;
        if (ParseHexByte(s[i], s[i + 1], b)) {
            out.push_back(b);
            i += 2;
        } else {
            ++i;
        }
    }
    return out;
}

std::vector<std::string> SplitTokens(const std::string& text) {
    std::vector<std::string> out;
    size_t i = 0;
    while (i < text.size()) {
        while (i < text.size() && (text[i] == ' ' || text[i] == ',' || text[i] == '\t' || text[i] == '\r' || text[i] == '\n')) ++i;
        if (i >= text.size()) break;
        size_t start = i;
        while (i < text.size() && text[i] != ' ' && text[i] != ',' && text[i] != '\t' && text[i] != '\r' && text[i] != '\n') ++i;
        out.push_back(text.substr(start, i - start));
    }
    return out;
}

bool IsCaptureToken(const std::string& tok) {
    if (tok.size() == 2) {
        char c0 = tok[0], c1 = tok[1];
        if ((c0 == 's' || c0 == 'S' || c0 == 'x' || c0 == 'X') && c1 >= '1' && c1 <= '9')
            return true;
    }
    return false;
}

bool IsWildcardToken(const std::string& tok) {
    return tok == "?" || tok == "??" || tok == "*" || tok == "**";
}

struct AobPattern {
    std::vector<uint8_t> bytes;
    std::vector<uint8_t> mask;
    size_t anchorIdx = 0;
    uint8_t anchorByte = 0;
};

bool BuildAobFromTokens(const std::vector<std::string>& toks, AobPattern& pat) {
    pat.bytes.clear();
    pat.mask.clear();
    int concrete = 0;
    bool hasAnchor = false;
    for (const auto& tok : toks) {
        if (IsWildcardToken(tok)) {
            pat.bytes.push_back(0);
            pat.mask.push_back(0);
        } else if (tok.size() == 2) {
            uint8_t b = 0;
            if (!ParseHexByte(tok[0], tok[1], b)) return false;
            if (!hasAnchor && b != 0x00 && b != 0x90) {
                pat.anchorIdx = pat.bytes.size();
                pat.anchorByte = b;
                hasAnchor = true;
            }
            pat.bytes.push_back(b);
            pat.mask.push_back(0xFF);
            ++concrete;
        } else {
            return false;
        }
    }
    if (concrete < 3 || pat.bytes.size() < 4) return false;
    if (!hasAnchor) {
        for (size_t k = 0; k < pat.mask.size(); ++k) {
            if (pat.mask[k] != 0) { pat.anchorIdx = k; pat.anchorByte = pat.bytes[k]; break; }
        }
    }
    return true;
}

bool ParseAob(const std::string& text, AobPattern& pat) {
    return BuildAobFromTokens(SplitTokens(text), pat);
}

// ---------------- Minimal Strict JSON Parser ----------------

class JsonParser {
    const std::string& src_;
    size_t pos_ = 0;

    void SkipWs() {
        while (pos_ < src_.size() && (src_[pos_] == ' ' || src_[pos_] == '\t' || src_[pos_] == '\r' || src_[pos_] == '\n'))
            ++pos_;
    }

    bool Consume(char c) {
        SkipWs();
        if (pos_ < src_.size() && src_[pos_] == c) { ++pos_; return true; }
        return false;
    }

    bool TryConsumeNull() {
        SkipWs();
        if (pos_ + 4 <= src_.size() && src_.compare(pos_, 4, "null") == 0) {
            pos_ += 4;
            return true;
        }
        return false;
    }

    bool ParseString(std::string& out) {
        SkipWs();
        if (pos_ >= src_.size() || src_[pos_] != '"') return false;
        ++pos_;
        out.clear();
        while (pos_ < src_.size()) {
            char c = src_[pos_++];
            if (c == '"') return true;
            if (c == '\\') {
                if (pos_ >= src_.size()) return false;
                char e = src_[pos_++];
                switch (e) {
                    case '"': out.push_back('"'); break;
                    case '\\': out.push_back('\\'); break;
                    case '/': out.push_back('/'); break;
                    case 'b': out.push_back('\b'); break;
                    case 'f': out.push_back('\f'); break;
                    case 'n': out.push_back('\n'); break;
                    case 'r': out.push_back('\r'); break;
                    case 't': out.push_back('\t'); break;
                    case 'u': {
                        if (pos_ + 4 > src_.size()) return false;
                        unsigned int cp = 0;
                        for (int k = 0; k < 4; ++k) {
                            char h = src_[pos_++];
                            cp <<= 4;
                            if (h >= '0' && h <= '9') cp |= static_cast<unsigned int>(h - '0');
                            else if (h >= 'a' && h <= 'f') cp |= static_cast<unsigned int>(h - 'a' + 10);
                            else if (h >= 'A' && h <= 'F') cp |= static_cast<unsigned int>(h - 'A' + 10);
                        }
                        if (cp < 0x80) {
                            out.push_back(static_cast<char>(cp));
                        } else if (cp < 0x800) {
                            out.push_back(static_cast<char>(0xC0 | (cp >> 6)));
                            out.push_back(static_cast<char>(0x80 | (cp & 0x3F)));
                        } else {
                            out.push_back(static_cast<char>(0xE0 | (cp >> 12)));
                            out.push_back(static_cast<char>(0x80 | ((cp >> 6) & 0x3F)));
                            out.push_back(static_cast<char>(0x80 | (cp & 0x3F)));
                        }
                        break;
                    }
                    default: out.push_back(e); break;
                }
            } else {
                out.push_back(c);
            }
        }
        return false;
    }

    bool ParseNullableString(std::string& out) {
        if (TryConsumeNull()) { out.clear(); return true; }
        return ParseString(out);
    }

    bool ParseInt64(int64_t& out) {
        SkipWs();
        if (pos_ >= src_.size()) return false;
        size_t start = pos_;
        if (src_[pos_] == '-') ++pos_;
        while (pos_ < src_.size() && src_[pos_] >= '0' && src_[pos_] <= '9') ++pos_;
        if (pos_ == start) return false;
        out = std::strtoll(src_.substr(start, pos_ - start).c_str(), nullptr, 10);
        return true;
    }

    bool ParseUInt64(uint64_t& out) {
        SkipWs();
        if (pos_ >= src_.size()) return false;
        size_t start = pos_;
        while (pos_ < src_.size() && src_[pos_] >= '0' && src_[pos_] <= '9') ++pos_;
        if (pos_ == start) return false;
        out = std::strtoull(src_.substr(start, pos_ - start).c_str(), nullptr, 10);
        return true;
    }

    bool ParseBool(bool& out) {
        SkipWs();
        if (src_.compare(pos_, 4, "true") == 0) { pos_ += 4; out = true; return true; }
        if (src_.compare(pos_, 5, "false") == 0) { pos_ += 5; out = false; return true; }
        return false;
    }

    bool SkipValue() {
        SkipWs();
        if (pos_ >= src_.size()) return false;
        char c = src_[pos_];
        if (c == '"') { std::string tmp; return ParseString(tmp); }
        if (c == '{') {
            ++pos_;
            if (Consume('}')) return true;
            while (true) {
                std::string k;
                if (!ParseString(k) || !Consume(':') || !SkipValue()) return false;
                if (Consume('}')) return true;
                if (!Consume(',')) return false;
            }
        }
        if (c == '[') {
            ++pos_;
            if (Consume(']')) return true;
            while (true) {
                if (!SkipValue()) return false;
                if (Consume(']')) return true;
                if (!Consume(',')) return false;
            }
        }
        while (pos_ < src_.size() && src_[pos_] != ',' && src_[pos_] != '}' && src_[pos_] != ']' && src_[pos_] != ' ' && src_[pos_] != '\n' && src_[pos_] != '\r' && src_[pos_] != '\t')
            ++pos_;
        return true;
    }

    bool ParseVariant(FlingAobVariant& v) {
        if (!Consume('{')) return false;
        if (Consume('}')) return true;
        while (true) {
            std::string key;
            if (!ParseString(key) || !Consume(':')) return false;
            if (key == "aobTemplate") { if (!ParseNullableString(v.aobTemplate)) return false; }
            else if (key == "originalTemplate") { if (!ParseNullableString(v.originalTemplate)) return false; }
            else if (key == "patchTemplate") { if (!ParseNullableString(v.patchTemplate)) return false; }
            else if (key == "patchOffsetInAob") { int64_t x = 0; if (!ParseInt64(x)) return false; v.patchOffsetInAob = static_cast<int>(x); }
            else if (key == "isCodeCave") { if (!ParseBool(v.isCodeCave)) return false; }
            else if (key == "subGroup") { int64_t x = 0; if (!ParseInt64(x)) return false; v.subGroup = static_cast<int>(x); }
            else if (key == "captureByteWidth") { int64_t x = 1; if (!ParseInt64(x)) return false; v.captureByteWidth = static_cast<int>(x); }
            else if (key == "anchorCaveName") { if (!ParseNullableString(v.anchorCaveName)) return false; }
            else if (key == "anchorWindowBytes") { int64_t x = 0; if (!ParseInt64(x)) return false; v.anchorWindowBytes = static_cast<int>(x); }
            else if (key == "placeholderPageBases") {
                if (!TryConsumeNull()) {
                    if (!Consume('[')) return false;
                    if (!Consume(']')) {
                        while (true) {
                            uint64_t u = 0;
                            if (!ParseUInt64(u)) return false;
                            v.placeholderPageBases.push_back(u);
                            if (Consume(']')) break;
                            if (!Consume(',')) return false;
                        }
                    }
                }
            }
            else { if (!SkipValue()) return false; }
            if (Consume('}')) return true;
            if (!Consume(',')) return false;
        }
    }

    bool ParseHelper(FlingHelperPayload& h) {
        if (!Consume('{')) return false;
        if (Consume('}')) return true;
        while (true) {
            std::string key;
            if (!ParseString(key) || !Consume(':')) return false;
            if (key == "caveOffset") { int64_t x = 0; if (!ParseInt64(x)) return false; h.caveOffset = static_cast<int>(x); }
            else if (key == "hex") { std::string s; if (!ParseNullableString(s)) return false; h.bytes = HexStringToBytes(s); }
            else { if (!SkipValue()) return false; }
            if (Consume('}')) return true;
            if (!Consume(',')) return false;
        }
    }

    bool ParseCaveNode(FlingCaveNode& n) {
        if (!Consume('{')) return false;
        if (Consume('}')) return true;
        while (true) {
            std::string key;
            if (!ParseString(key) || !Consume(':')) return false;
            if (key == "caveName") { if (!ParseNullableString(n.caveName)) return false; }
            else if (key == "relocationParentCaveName") { if (!ParseNullableString(n.relocationParentCaveName)) return false; }
            else if (key == "isOptionalSibling") { if (!ParseBool(n.isOptionalSibling)) return false; }
            else if (key == "variants") {
                if (!TryConsumeNull()) {
                    if (!Consume('[')) return false;
                    if (!Consume(']')) {
                        while (true) {
                            FlingAobVariant v;
                            if (!ParseVariant(v)) return false;
                            n.variants.push_back(std::move(v));
                            if (Consume(']')) break;
                            if (!Consume(',')) return false;
                        }
                    }
                }
            }
            else if (key == "helpers") {
                if (!TryConsumeNull()) {
                    if (!Consume('[')) return false;
                    if (!Consume(']')) {
                        while (true) {
                            FlingHelperPayload h;
                            if (!ParseHelper(h)) return false;
                            n.helpers.push_back(std::move(h));
                            if (Consume(']')) break;
                            if (!Consume(',')) return false;
                        }
                    }
                }
            }
            else { if (!SkipValue()) return false; }
            if (Consume('}')) return true;
            if (!Consume(',')) return false;
        }
    }

    bool ParseCaveFamily(FlingCaveFamily& f) {
        if (!Consume('{')) return false;
        if (Consume('}')) return true;
        while (true) {
            std::string key;
            if (!ParseString(key) || !Consume(':')) return false;
            if (key == "familyRootName") { if (!ParseNullableString(f.familyRootName)) return false; }
            else if (key == "ownerCaveName") { if (!ParseNullableString(f.ownerCaveName)) return false; }
            else if (key == "nodes") {
                if (!TryConsumeNull()) {
                    if (!Consume('[')) return false;
                    if (!Consume(']')) {
                        while (true) {
                            FlingCaveNode n;
                            if (!ParseCaveNode(n)) return false;
                            f.nodes.push_back(std::move(n));
                            if (Consume(']')) break;
                            if (!Consume(',')) return false;
                        }
                    }
                }
            }
            else { if (!SkipValue()) return false; }
            if (Consume('}')) return true;
            if (!Consume(',')) return false;
        }
    }

    bool ParseEntry(SpecEntry& e) {
        if (!Consume('{')) return false;
        if (Consume('}')) return true;
        while (true) {
            std::string key;
            if (!ParseString(key) || !Consume(':')) return false;
            if (key == "id") { if (!ParseNullableString(e.id)) return false; }
            else if (key == "name") { if (!ParseNullableString(e.name)) return false; }
            else if (key == "hotkeyLabel") { if (!ParseNullableString(e.hotkeyLabel)) return false; }
            else if (key == "mainKeyLabel") { if (!ParseNullableString(e.mainKeyLabel)) return false; }
            else if (key == "hotkeyVk") { int64_t v = 0; if (!ParseInt64(v)) return false; e.hotkeyVk = static_cast<int>(v); }
            else if (key == "mainKeyVk") { int64_t v = 0; if (!ParseInt64(v)) return false; e.mainKeyVk = static_cast<int>(v); }
            else if (key == "mainKeyShift") { if (!ParseBool(e.mainKeyShift)) return false; }
            else if (key == "kind") { if (!ParseNullableString(e.kind)) return false; }
            else if (key == "moduleName") { if (!ParseNullableString(e.moduleName)) return false; }
            else if (key == "aobPattern") { if (!ParseNullableString(e.aobPattern)) return false; }
            else if (key == "patchOffset") { int64_t v = 0; if (!ParseInt64(v)) return false; e.patchOffset = static_cast<int>(v); }
            else if (key == "patchHex") { std::string h; if (!ParseNullableString(h)) return false; e.patchBytes = HexStringToBytes(h); }
            else if (key == "caveHex") { std::string h; if (!ParseNullableString(h)) return false; e.caveBytes = HexStringToBytes(h); }
            else if (key == "caveReturnRelOffset") { int64_t v = -1; if (!ParseInt64(v)) return false; e.caveReturnRelOffset = static_cast<int>(v); }
            else if (key == "staticOffset") { if (!ParseUInt64(e.staticOffset)) return false; }
            else if (key == "pointerOffsets") {
                if (!TryConsumeNull()) {
                    if (!Consume('[')) return false;
                    if (!Consume(']')) {
                        while (true) {
                            int64_t off = 0;
                            if (!ParseInt64(off)) return false;
                            e.pointerOffsets.push_back(off);
                            if (Consume(']')) break;
                            if (!Consume(',')) return false;
                        }
                    }
                }
            }
            else if (key == "valueKind") { if (!ParseNullableString(e.valueKind)) return false; }
            else if (key == "targetValue") { if (!ParseNullableString(e.targetValue)) return false; }
            else if (key == "engineFieldName") { if (!ParseNullableString(e.engineFieldName)) return false; }
            else if (key == "engineFieldType") { if (!ParseNullableString(e.engineFieldType)) return false; }
            else if (key == "slotOffset") { int64_t v = 0; if (!ParseInt64(v)) return false; e.slotOffset = static_cast<int>(v); }
            else if (key == "flingVariants") {
                if (!TryConsumeNull()) {
                    if (!Consume('[')) return false;
                    if (!Consume(']')) {
                        while (true) {
                            FlingAobVariant v;
                            if (!ParseVariant(v)) return false;
                            e.flingVariants.push_back(std::move(v));
                            if (Consume(']')) break;
                            if (!Consume(',')) return false;
                        }
                    }
                }
            }
            else if (key == "caveFamilyIndices") {
                if (!TryConsumeNull()) {
                    if (!Consume('[')) return false;
                    if (!Consume(']')) {
                        while (true) {
                            int64_t idx = 0;
                            if (!ParseInt64(idx)) return false;
                            e.caveFamilyIndices.push_back(static_cast<int>(idx));
                            if (Consume(']')) break;
                            if (!Consume(',')) return false;
                        }
                    }
                }
            }
            else if (key == "caveChainBindings") {
                if (!TryConsumeNull()) {
                    if (!Consume('[')) return false;
                    if (!Consume(']')) {
                        while (true) {
                            if (!Consume('{')) return false;
                            FlingChainBinding b;
                            if (!Consume('}')) {
                                while (true) {
                                    std::string bk;
                                    if (!ParseString(bk) || !Consume(':')) return false;
                                    if (bk == "familyIndex") { int64_t v = -1; if (!ParseInt64(v)) return false; b.familyIndex = static_cast<int>(v); }
                                    else if (bk == "slotOffset") { int64_t v = 0; if (!ParseInt64(v)) return false; b.slotOffset = static_cast<int>(v); }
                                    else if (bk == "valueKind") { if (!ParseNullableString(b.valueKind)) return false; }
                                    else { if (!SkipValue()) return false; }
                                    if (Consume('}')) break;
                                    if (!Consume(',')) return false;
                                }
                            }
                            e.caveChainBindings.push_back(std::move(b));
                            if (Consume(']')) break;
                            if (!Consume(',')) return false;
                        }
                    }
                }
            }
            else { if (!SkipValue()) return false; }

            if (Consume('}')) return true;
            if (!Consume(',')) return false;
        }
    }

public:
    explicit JsonParser(const std::string& src) : src_(src) {}

    bool ParseSpec(TrainerSpec& spec) {
        if (!Consume('{')) return false;
        if (Consume('}')) return true;
        while (true) {
            std::string key;
            if (!ParseString(key) || !Consume(':')) return false;
            if (key == "formatVersion") { int64_t v = 1; if (!ParseInt64(v)) return false; spec.formatVersion = static_cast<int>(v); }
            else if (key == "mode") { if (!ParseNullableString(spec.mode)) return false; }
            else if (key == "gameTitle") { if (!ParseNullableString(spec.gameTitle)) return false; }
            else if (key == "processName") { if (!ParseNullableString(spec.processName)) return false; }
            else if (key == "subtitle") { if (!ParseNullableString(spec.subtitle)) return false; }
            else if (key == "entries") {
                if (!TryConsumeNull()) {
                    if (!Consume('[')) return false;
                    if (!Consume(']')) {
                        while (true) {
                            SpecEntry entry;
                            if (!ParseEntry(entry)) return false;
                            spec.entries.push_back(std::move(entry));
                            if (Consume(']')) break;
                            if (!Consume(',')) return false;
                        }
                    }
                }
            }
            else if (key == "caveFamilies") {
                if (!TryConsumeNull()) {
                    if (!Consume('[')) return false;
                    if (!Consume(']')) {
                        while (true) {
                            FlingCaveFamily fam;
                            if (!ParseCaveFamily(fam)) return false;
                            spec.caveFamilies.push_back(std::move(fam));
                            if (Consume(']')) break;
                            if (!Consume(',')) return false;
                        }
                    }
                }
            }
            else { if (!SkipValue()) return false; }

            if (Consume('}')) return true;
            if (!Consume(',')) return false;
        }
    }
};

// ---------------- Spec Loader (PE RT_RCDATA #101 -> Legacy EOF -> Sibling JSON) ----------------

bool LoadSpecFromSelfOrSibling(TrainerSpec& spec, std::string& errOut) {
    // 1. Primary: Standard Win32 PE RT_RCDATA resource #101 ([CLMT, CRC32, UTF-8 JSON])
    HRSRC hRes = FindResourceW(nullptr, MAKEINTRESOURCEW(kResourceSpecId), RT_RCDATA);
    if (hRes) {
        DWORD resSize = SizeofResource(nullptr, hRes);
        HGLOBAL hMem = LoadResource(nullptr, hRes);
        if (hMem && resSize > 8 && resSize < 16 * 1024 * 1024) {
            const uint8_t* ptr = static_cast<const uint8_t*>(LockResource(hMem));
            if (ptr) {
                uint32_t magic = 0, expectedCrc = 0;
                std::memcpy(&magic, ptr, 4);
                std::memcpy(&expectedCrc, ptr + 4, 4);
                if (magic == kMagic) {
                    const uint8_t* jsonBytes = ptr + 8;
                    size_t jsonLen = static_cast<size_t>(resSize - 8);
                    uint32_t actualCrc = ComputeCrc32(jsonBytes, jsonLen);
                    if (actualCrc != expectedCrc) {
                        errOut = "CRC mismatch in PE RT_RCDATA spec";
                        return false;
                    }
                    std::string json(reinterpret_cast<const char*>(jsonBytes), jsonLen);
                    JsonParser p(json);
                    if (!p.ParseSpec(spec)) {
                        errOut = "Failed to parse PE RT_RCDATA JSON spec";
                        return false;
                    }
                    return true;
                }
            }
        }
    }

    wchar_t selfPath[MAX_PATH] = {};
    if (GetModuleFileNameW(nullptr, selfPath, MAX_PATH) == 0) {
        errOut = "GetModuleFileNameW failed";
        return false;
    }

    // 2. Fallback: Legacy EOF overlay [jsonLen, crc32, CLMT]
    HANDLE hFile = CreateFileW(selfPath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (hFile != INVALID_HANDLE_VALUE) {
        LARGE_INTEGER fSize = {};
        if (GetFileSizeEx(hFile, &fSize) && fSize.QuadPart > 12) {
            LARGE_INTEGER seekPos = {};
            seekPos.QuadPart = fSize.QuadPart - 12;
            SetFilePointerEx(hFile, seekPos, nullptr, FILE_BEGIN);
            uint32_t trailer[3] = {};
            DWORD rd = 0;
            if (ReadFile(hFile, trailer, 12, &rd, nullptr) && rd == 12 && trailer[2] == kMagic) {
                uint32_t jsonLen = trailer[0];
                uint32_t expectedCrc = trailer[1];
                if (jsonLen > 0 && jsonLen < 16 * 1024 * 1024 && fSize.QuadPart >= static_cast<LONGLONG>(jsonLen) + 12) {
                    std::string json(jsonLen, '\0');
                    seekPos.QuadPart = fSize.QuadPart - 12 - static_cast<LONGLONG>(jsonLen);
                    SetFilePointerEx(hFile, seekPos, nullptr, FILE_BEGIN);
                    if (ReadFile(hFile, json.data(), jsonLen, &rd, nullptr) && rd == jsonLen) {
                        uint32_t actualCrc = ComputeCrc32(reinterpret_cast<const uint8_t*>(json.data()), json.size());
                        CloseHandle(hFile);
                        if (actualCrc != expectedCrc) {
                            errOut = "CRC mismatch in legacy EOF spec";
                            return false;
                        }
                        JsonParser p(json);
                        if (!p.ParseSpec(spec)) {
                            errOut = "Failed to parse legacy EOF JSON spec";
                            return false;
                        }
                        return true;
                    }
                }
            }
        }
        CloseHandle(hFile);
    }

    // 3. Fallback: Sibling trainer-spec.json (Scheme B portable directory)
    std::wstring dir(selfPath);
    size_t slash = dir.find_last_of(L"\\/");
    if (slash != std::wstring::npos) {
        std::wstring specPath = dir.substr(0, slash + 1) + L"trainer-spec.json";
        HANDLE hs = CreateFileW(specPath.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (hs != INVALID_HANDLE_VALUE) {
            LARGE_INTEGER sz = {};
            if (GetFileSizeEx(hs, &sz) && sz.QuadPart > 0 && sz.QuadPart < 16 * 1024 * 1024) {
                std::string json(static_cast<size_t>(sz.QuadPart), '\0');
                DWORD rd = 0;
                ReadFile(hs, json.data(), static_cast<DWORD>(json.size()), &rd, nullptr);
                CloseHandle(hs);
                JsonParser p(json);
                if (p.ParseSpec(spec)) return true;
                errOut = "Failed to parse sibling trainer-spec.json";
                return false;
            }
            CloseHandle(hs);
        }
    }

    errOut = "No embedded CLMT spec or sibling trainer-spec.json found";
    return false;
}

// ---------------- Process / Memory / Patch Engine ----------------

struct ModuleSpan {
    std::string name;
    std::string exePath;
    uint64_t base = 0;
    size_t size = 0;
};

struct RuntimeState {
    TrainerSpec spec;
    DWORD pid = 0;
    HANDLE hProc = nullptr;
    std::vector<ModuleSpan> modules;
    bool useMainKeys = false;
    bool prevKeyDown[64] = {};
    bool prevDisableAllDown = false;
    // Shared deployed FLiNG named caves (deduplicated across Ctrl+Num 1..0 entries)
    std::unordered_map<std::string, DeployedNamedCave> deployedNamedCaves;
    std::vector<std::string> deployedNamedCaveOrder;
    // Scheme B optional probe process bridge
    HANDLE hProbeProc = nullptr;
    HANDLE hProbeStdinWr = nullptr;
    HANDLE hProbeStdoutRd = nullptr;
    // Scroll & hover UI state (logical pixels)
    int scrollY = 0;
    int maxScrollY = 0;
    int hoverRow = -1;
    bool hoverDisableAll = false;
    bool hoverKeyMode = false;
    bool hoverApplyBtn = false;
    bool draggingThumb = false;
    int dragStartMouseY = 0;
    int dragStartScrollY = 0;
};

RuntimeState g_state;
HWND g_hwnd = nullptr;
UINT g_dpi = 96;
std::vector<HWND> g_itemEdits;
HFONT g_fontEdit = nullptr;
HBRUSH g_brEditBg = nullptr;

int S(int logicalPx) {
    return MulDiv(logicalPx, static_cast<int>(g_dpi), 96);
}

float SF(float logicalPx) {
    return logicalPx * (static_cast<float>(g_dpi) / 96.0f);
}

bool IsNumericInputEntry(const SpecEntry& e) {
    return e.kind == "fling_cave_input"
        || e.kind == "third_party_cave_input"
        || e.kind == "pointer_scalar"
        || (e.kind == "engine_field" && e.engineFieldType != "Bool" && !e.engineFieldType.empty());
}

std::string JsonEscape(const std::string& s) {
    std::string out;
    out.reserve(s.size() + 8);
    for (char c : s) {
        switch (c) {
            case '"': out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            default: out.push_back(c); break;
        }
    }
    return out;
}

void RefreshModules(DWORD pid, std::vector<ModuleSpan>& out) {
    out.clear();
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, pid);
    if (snap == INVALID_HANDLE_VALUE) return;
    MODULEENTRY32W me = {};
    me.dwSize = sizeof(me);
    if (Module32FirstW(snap, &me)) {
        do {
            ModuleSpan ms;
            ms.name = WideToUtf8(me.szModule);
            ms.exePath = WideToUtf8(me.szExePath);
            ms.base = reinterpret_cast<uint64_t>(me.modBaseAddr);
            ms.size = static_cast<size_t>(me.modBaseSize);
            out.push_back(std::move(ms));
        } while (Module32NextW(snap, &me));
    }
    CloseHandle(snap);
}

DWORD FindProcessByName(const std::string& targetName) {
    if (targetName.empty()) return 0;
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap == INVALID_HANDLE_VALUE) return 0;
    PROCESSENTRY32W pe = {};
    pe.dwSize = sizeof(pe);
    DWORD found = 0;
    if (Process32FirstW(snap, &pe)) {
        do {
            if (EqualsIgnoreCase(WideToUtf8(pe.szExeFile), targetName)) {
                found = pe.th32ProcessID;
                break;
            }
        } while (Process32NextW(snap, &pe));
    }
    CloseHandle(snap);
    return found;
}

bool IsProcessAlive(HANDLE h) {
    if (!h) return false;
    DWORD code = 0;
    return GetExitCodeProcess(h, &code) && code == STILL_ACTIVE;
}

bool EncodeScalar(const std::string& kind, const std::string& rawText, std::vector<uint8_t>& out) {
    out.clear();
    size_t start = 0;
    while (start < rawText.size() && std::isspace(static_cast<unsigned char>(rawText[start]))) ++start;
    size_t end = rawText.size();
    while (end > start && std::isspace(static_cast<unsigned char>(rawText[end - 1]))) --end;
    if (start >= end) return false;
    std::string text = rawText.substr(start, end - start);

    char* endPtr = nullptr;
    errno = 0;
    if (kind == "Int32" || kind.empty()) {
        long long v = std::strtoll(text.c_str(), &endPtr, 10);
        if (errno == ERANGE || endPtr == text.c_str() || *endPtr != '\0' || v < INT32_MIN || v > INT32_MAX) return false;
        int32_t v32 = static_cast<int32_t>(v);
        out.resize(4);
        std::memcpy(out.data(), &v32, 4);
        return true;
    }
    if (kind == "Int64") {
        long long v = std::strtoll(text.c_str(), &endPtr, 10);
        if (errno == ERANGE || endPtr == text.c_str() || *endPtr != '\0') return false;
        int64_t v64 = static_cast<int64_t>(v);
        out.resize(8);
        std::memcpy(out.data(), &v64, 8);
        return true;
    }
    if (kind == "Float32") {
        float v = std::strtof(text.c_str(), &endPtr);
        if (errno == ERANGE || endPtr == text.c_str() || *endPtr != '\0' || !std::isfinite(v)) return false;
        out.resize(4);
        std::memcpy(out.data(), &v, 4);
        return true;
    }
    if (kind == "Float64") {
        double v = std::strtod(text.c_str(), &endPtr);
        if (errno == ERANGE || endPtr == text.c_str() || *endPtr != '\0' || !std::isfinite(v)) return false;
        out.resize(8);
        std::memcpy(out.data(), &v, 8);
        return true;
    }
    if (kind == "Int16") {
        long long v = std::strtoll(text.c_str(), &endPtr, 10);
        if (errno == ERANGE || endPtr == text.c_str() || *endPtr != '\0' || v < INT16_MIN || v > INT16_MAX) return false;
        int16_t v16 = static_cast<int16_t>(v);
        out.resize(2);
        std::memcpy(out.data(), &v16, 2);
        return true;
    }
    if (kind == "UInt16") {
        if (text[0] == '-') return false;
        unsigned long long v = std::strtoull(text.c_str(), &endPtr, 10);
        if (errno == ERANGE || endPtr == text.c_str() || *endPtr != '\0' || v > UINT16_MAX) return false;
        uint16_t v16 = static_cast<uint16_t>(v);
        out.resize(2);
        std::memcpy(out.data(), &v16, 2);
        return true;
    }
    if (kind == "Byte") {
        if (text[0] == '-') return false;
        unsigned long long v = std::strtoull(text.c_str(), &endPtr, 10);
        if (errno == ERANGE || endPtr == text.c_str() || *endPtr != '\0' || v > UINT8_MAX) return false;
        out.push_back(static_cast<uint8_t>(v));
        return true;
    }
    return false;
}

bool ResolvePointerChain(HANDLE hProc, const std::vector<ModuleSpan>& mods, const SpecEntry& e, uint64_t& outAddr) {
    uint64_t base = e.staticOffset;
    if (!e.moduleName.empty()) {
        bool found = false;
        for (const auto& m : mods) {
            if (EqualsIgnoreCase(m.name, e.moduleName)) {
                base = m.base + e.staticOffset;
                found = true;
                break;
            }
        }
        if (!found) return false;
    }
    if (base < 0x10000ULL) return false;
    if (e.pointerOffsets.empty()) {
        outAddr = base;
        return true;
    }
    uint64_t cur = base;
    for (int64_t off : e.pointerOffsets) {
        uint64_t ptr = 0;
        SIZE_T rd = 0;
        if (!ReadProcessMemory(hProc, reinterpret_cast<LPCVOID>(cur), &ptr, 8, &rd) || rd != 8 || ptr < 0x10000ULL)
            return false;
        cur = static_cast<uint64_t>(static_cast<int64_t>(ptr) + off);
    }
    outAddr = cur;
    return cur >= 0x10000ULL;
}

bool ReadProcessChunkWithFallback(HANDLE hProc, uint64_t addr, uint8_t* buf, size_t len) {
    SIZE_T actual = 0;
    if (ReadProcessMemory(hProc, reinterpret_cast<LPCVOID>(addr), buf, len, &actual) && actual == len)
        return true;
    // Page-by-page fallback for modules with unreadable guard/unmapped gaps
    bool any = false;
    std::memset(buf, 0, len);
    constexpr size_t kPage = 4096;
    size_t off = 0;
    while (off < len) {
        size_t chunk = std::min(kPage, len - off);
        SIZE_T rd = 0;
        if (ReadProcessMemory(hProc, reinterpret_cast<LPCVOID>(addr + off), buf + off, chunk, &rd) && rd > 0)
            any = true;
        off += chunk;
    }
    return any;
}

void ScanRangesForAob(HANDLE hProc, const std::vector<std::pair<uint64_t, size_t>>& ranges, const AobPattern& pat, std::vector<uint64_t>& hits, size_t maxHits = 4) {
    constexpr size_t kChunk = 2 * 1024 * 1024;
    std::vector<uint8_t> buf(kChunk + pat.bytes.size());

    for (const auto& r : ranges) {
        size_t off = 0;
        while (off < r.second && hits.size() < maxHits) {
            size_t toRead = std::min(kChunk, r.second - off);
            size_t readOverlap = std::min(toRead + pat.bytes.size() - 1, r.second - off);
            if (readOverlap >= pat.bytes.size() && ReadProcessChunkWithFallback(hProc, r.first + off, buf.data(), readOverlap)) {
                size_t limit = readOverlap - pat.bytes.size();
                size_t pos = pat.anchorIdx;
                while (pos - pat.anchorIdx <= limit && hits.size() < maxHits) {
                    const void* found = std::memchr(buf.data() + pos, pat.anchorByte, readOverlap - pos);
                    if (!found) break;
                    size_t anchorPos = static_cast<const uint8_t*>(found) - buf.data();
                    size_t start = anchorPos - pat.anchorIdx;
                    if (start > limit) break;
                    bool ok = true;
                    for (size_t k = 0; k < pat.bytes.size(); ++k) {
                        if (pat.mask[k] != 0 && buf[start + k] != pat.bytes[k]) { ok = false; break; }
                    }
                    if (ok) hits.push_back(r.first + off + start);
                    pos = anchorPos + 1;
                }
            }
            off += toRead;
        }
    }
}

std::vector<uint64_t> FindAobInProcess(HANDLE hProc, const std::vector<ModuleSpan>& mods, const std::string& modFilter, const AobPattern& pat, bool scanAllExecFallback) {
    std::vector<uint64_t> hits;
    std::vector<std::pair<uint64_t, size_t>> ranges;

    if (!scanAllExecFallback) {
        std::string gameDirPrefix;
        if (!mods.empty() && !mods[0].exePath.empty()) {
            size_t slash = mods[0].exePath.find_last_of("\\/");
            if (slash != std::string::npos) {
                gameDirPrefix = mods[0].exePath.substr(0, slash + 1);
            }
        }
        for (size_t i = 0; i < mods.size(); ++i) {
            const auto& m = mods[i];
            if (m.size == 0) continue;
            bool matchMod = !modFilter.empty()
                ? EqualsIgnoreCase(m.name, modFilter)
                : (i == 0 || (!gameDirPrefix.empty() && StartsWithIgnoreCase(m.exePath, gameDirPrefix)));
            if (!matchMod) continue;
            // Scan only committed executable pages within this module (skips .rdata/.data/.rsrc for speed & accuracy)
            uint64_t modEnd = m.base + m.size;
            uint64_t cur = m.base;
            MEMORY_BASIC_INFORMATION mbi = {};
            while (cur < modEnd && VirtualQueryEx(hProc, reinterpret_cast<LPCVOID>(cur), &mbi, sizeof(mbi)) == sizeof(mbi)) {
                uint64_t regBase = reinterpret_cast<uint64_t>(mbi.BaseAddress);
                uint64_t regEnd = regBase + mbi.RegionSize;
                bool exec = (mbi.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY)) != 0;
                if (mbi.State == MEM_COMMIT && exec && (mbi.Protect & PAGE_GUARD) == 0) {
                    uint64_t lo = std::max(cur, regBase);
                    uint64_t hi = std::min(modEnd, regEnd);
                    if (hi > lo) ranges.emplace_back(lo, static_cast<size_t>(hi - lo));
                }
                if (regEnd <= cur) break;
                cur = regEnd;
            }
        }
    } else {
        uint64_t cursor = 0x10000ULL;
        MEMORY_BASIC_INFORMATION mbi = {};
        while (cursor < 0x00007FFFFFFFFFFFULL && VirtualQueryEx(hProc, reinterpret_cast<LPCVOID>(cursor), &mbi, sizeof(mbi)) == sizeof(mbi)) {
            bool exec = (mbi.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY)) != 0;
            if (mbi.State == MEM_COMMIT && exec && (mbi.Protect & PAGE_GUARD) == 0 && mbi.RegionSize > 0 && mbi.RegionSize <= 64 * 1024 * 1024) {
                ranges.emplace_back(reinterpret_cast<uint64_t>(mbi.BaseAddress), static_cast<size_t>(mbi.RegionSize));
            }
            uint64_t next = reinterpret_cast<uint64_t>(mbi.BaseAddress) + mbi.RegionSize;
            if (next <= cursor) break;
            cursor = next;
        }
    }

    ScanRangesForAob(hProc, ranges, pat, hits, 4);
    return hits;
}

std::vector<uint64_t> FindAobInRange(HANDLE hProc, uint64_t baseAddr, size_t size, const AobPattern& pat) {
    std::vector<uint64_t> hits;
    std::vector<std::pair<uint64_t, size_t>> ranges = { { baseAddr, size } };
    ScanRangesForAob(hProc, ranges, pat, hits, 4);
    return hits;
}

// Allocate near code cave initially as PAGE_READWRITE (safer PE hygiene than raw PAGE_EXECUTE_READWRITE).
// Callers write shellcode/helpers/relocations first, then call VirtualProtectEx to transition to RX or RWX.
uint64_t AllocNearCaveRW(HANDLE hProc, uint64_t nearAddr, size_t size) {
    constexpr uint64_t kGran = 0x10000ULL;
    constexpr uint64_t kMaxSpan = 0x70000000ULL;
    uint64_t aligned = nearAddr & ~(kGran - 1);
    for (uint64_t step = kGran; step <= kMaxSpan; step += kGran) {
        if (aligned > step + 0x10000ULL) {
            void* p = VirtualAllocEx(hProc, reinterpret_cast<LPVOID>(aligned - step), size, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (p) return reinterpret_cast<uint64_t>(p);
        }
        if (aligned + step < 0x00007FFFFFFF0000ULL) {
            void* p = VirtualAllocEx(hProc, reinterpret_cast<LPVOID>(aligned + step), size, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (p) return reinterpret_cast<uint64_t>(p);
        }
    }
    return 0;
}

bool RestoreRawSite(HANDLE hProc, const AppliedSite& s) {
    if (s.siteAddr == 0 || s.originalBytes.empty()) return true;
    bool ok = true;
    if (hProc && IsProcessAlive(hProc)) {
        DWORD oldProt = 0;
        if (VirtualProtectEx(hProc, reinterpret_cast<LPVOID>(s.siteAddr), s.originalBytes.size(), PAGE_EXECUTE_READWRITE, &oldProt)) {
            SIZE_T wr = 0;
            ok = WriteProcessMemory(hProc, reinterpret_cast<LPVOID>(s.siteAddr), s.originalBytes.data(), s.originalBytes.size(), &wr)
                 && wr == s.originalBytes.size();
            FlushInstructionCache(hProc, reinterpret_cast<LPCVOID>(s.siteAddr), s.originalBytes.size());
            VirtualProtectEx(hProc, reinterpret_cast<LPVOID>(s.siteAddr), s.originalBytes.size(), oldProt, &oldProt);
        } else {
            ok = false;
        }
        // Only release the code cave when the jump site was cleanly restored; brief grace delay drains in-flight threads.
        if (ok && s.caveAddr != 0) {
            Sleep(15);
            VirtualFreeEx(hProc, reinterpret_cast<LPVOID>(s.caveAddr), 0, MEM_RELEASE);
        }
    }
    return ok;
}

bool TryResolveTemplateBytes(const std::string& tmpl, const std::unordered_map<std::string, std::vector<uint8_t>>& captures, std::vector<uint8_t>& out) {
    out.clear();
    auto toks = SplitTokens(tmpl);
    for (const auto& tok : toks) {
        if (IsCaptureToken(tok)) {
            auto it = captures.find(ToLowerAscii(tok));
            if (it == captures.end() || it->second.empty()) return false;
            out.insert(out.end(), it->second.begin(), it->second.end());
        } else if (tok.size() == 2) {
            uint8_t b = 0;
            if (!ParseHexByte(tok[0], tok[1], b)) return false;
            out.push_back(b);
        } else {
            return false;
        }
    }
    return !out.empty();
}

int RelocatePlaceholderAddresses(std::vector<uint8_t>& shellcode, uint64_t parentCaveBase, const std::vector<uint64_t>& explicitPages) {
    if (shellcode.size() < 8 || parentCaveBase == 0) return 0;
    std::unordered_set<uint64_t> allowedPages;
    for (uint64_t p : explicitPages) allowedPages.insert(p & ~0xFFFULL);

    int relocated = 0;
    for (size_t i = 0; i + 8 <= shellcode.size(); ++i) {
        uint64_t val = 0;
        std::memcpy(&val, shellcode.data() + i, 8);
        if (val < 0x00007F0000000000ULL || val >= 0x0000800000000000ULL) continue;
        uint64_t page = val & ~0xFFFULL;
        uint64_t low12 = val & 0xFFFULL;
        bool match = !allowedPages.empty() ? (allowedPages.find(page) != allowedPages.end()) : (low12 >= 0x100ULL);
        if (!match) continue;
        uint64_t target = parentCaveBase + low12;
        std::memcpy(shellcode.data() + i, &target, 8);
        ++relocated;
        i += 7;
    }
    return relocated;
}

bool TryMatchAndResolveFlingVariant(
    HANDLE hProc,
    const std::string& modFilter,
    const FlingAobVariant& variant,
    bool hasCustomRange,
    uint64_t customBase,
    size_t customSize,
    uint64_t& outHitAddr,
    std::vector<uint8_t>& outExpectedOrig,
    std::vector<uint8_t>& outResolvedPatch)
{
    int capWidth = std::clamp(variant.captureByteWidth, 1, 4);
    auto aobTokens = SplitTokens(variant.aobTemplate);
    std::vector<std::string> expandedScan;
    std::vector<std::pair<std::string, size_t>> capturePos;
    for (const auto& tok : aobTokens) {
        if (IsCaptureToken(tok)) {
            capturePos.emplace_back(ToLowerAscii(tok), expandedScan.size());
            for (int k = 0; k < capWidth; ++k) expandedScan.push_back("??");
        } else if (IsWildcardToken(tok)) {
            expandedScan.push_back("??");
        } else {
            expandedScan.push_back(tok);
        }
    }

    AobPattern pat;
    if (!BuildAobFromTokens(expandedScan, pat)) return false;

    std::vector<uint64_t> hits;
    if (hasCustomRange) {
        hits = FindAobInRange(hProc, customBase, customSize, pat);
    } else {
        hits = FindAobInProcess(hProc, g_state.modules, modFilter, pat, false);
        if (hits.empty()) {
            hits = FindAobInProcess(hProc, g_state.modules, "", pat, true);
        }
    }
    if (hits.size() != 1) return false;

    uint64_t hitAddr = hits[0];
    std::vector<uint8_t> aobWindow(expandedScan.size());
    SIZE_T rd = 0;
    if (!ReadProcessMemory(hProc, reinterpret_cast<LPCVOID>(hitAddr), aobWindow.data(), aobWindow.size(), &rd) || rd != aobWindow.size())
        return false;

    std::unordered_map<std::string, std::vector<uint8_t>> captures;
    for (const auto& cp : capturePos) {
        if (captures.find(cp.first) == captures.end() && cp.second + static_cast<size_t>(capWidth) <= aobWindow.size()) {
            captures[cp.first] = std::vector<uint8_t>(aobWindow.begin() + static_cast<ptrdiff_t>(cp.second),
                aobWindow.begin() + static_cast<ptrdiff_t>(cp.second + static_cast<size_t>(capWidth)));
        }
    }

    if (!TryResolveTemplateBytes(variant.originalTemplate, captures, outExpectedOrig)
        || !TryResolveTemplateBytes(variant.patchTemplate, captures, outResolvedPatch))
        return false;

    uint64_t siteAddr = static_cast<uint64_t>(static_cast<int64_t>(hitAddr) + variant.patchOffsetInAob);
    std::vector<uint8_t> liveOrig(outExpectedOrig.size());
    if (!ReadProcessMemory(hProc, reinterpret_cast<LPCVOID>(siteAddr), liveOrig.data(), liveOrig.size(), &rd) || rd != liveOrig.size())
        return false;
    if (liveOrig != outExpectedOrig)
        return false;

    outHitAddr = hitAddr;
    return true;
}

bool EnableFlingMultiSwitch(SpecEntry& e) {
    if (e.flingVariants.empty()) {
        e.hasError = true;
        e.statusText = "缺少补丁变体";
        return false;
    }

    // Group variants by subGroup ascending
    std::map<int, std::vector<const FlingAobVariant*>> groups;
    for (const auto& v : e.flingVariants) {
        groups[v.subGroup].push_back(&v);
    }

    std::vector<AppliedSite> applied;
    for (const auto& kv : groups) {
        for (const FlingAobVariant* vp : kv.second) {
            const FlingAobVariant& variant = *vp;
            uint64_t hitAddr = 0;
            std::vector<uint8_t> expectedOrig, resolvedPatch;
            if (!TryMatchAndResolveFlingVariant(g_state.hProc, e.moduleName, variant, false, 0, 0, hitAddr, expectedOrig, resolvedPatch))
                continue;

            uint64_t siteAddr = static_cast<uint64_t>(static_cast<int64_t>(hitAddr) + variant.patchOffsetInAob);
            size_t overwriteLen = expectedOrig.size();
            uint64_t caveAddr = 0;
            std::vector<uint8_t> sitePatch;

            if (variant.isCodeCave) {
                if (overwriteLen < 5 || resolvedPatch.size() > 65536 - 5) continue;
                size_t caveAllocSize = std::max<size_t>(4096, resolvedPatch.size() + 5);
                caveAddr = AllocNearCaveRW(g_state.hProc, siteAddr, caveAllocSize);
                if (caveAddr == 0) continue;

                int64_t relToCave = static_cast<int64_t>(caveAddr) - static_cast<int64_t>(siteAddr + 5);
                uint64_t retAddr = siteAddr + overwriteLen;
                int64_t relBack = static_cast<int64_t>(retAddr) - static_cast<int64_t>(caveAddr + resolvedPatch.size() + 5);
                if (relToCave < INT32_MIN || relToCave > INT32_MAX || relBack < INT32_MIN || relBack > INT32_MAX) {
                    VirtualFreeEx(g_state.hProc, reinterpret_cast<LPVOID>(caveAddr), 0, MEM_RELEASE);
                    continue;
                }

                std::vector<uint8_t> cavePayload(resolvedPatch.size() + 5);
                std::memcpy(cavePayload.data(), resolvedPatch.data(), resolvedPatch.size());
                cavePayload[resolvedPatch.size()] = 0xE9;
                int32_t relBack32 = static_cast<int32_t>(relBack);
                std::memcpy(cavePayload.data() + resolvedPatch.size() + 1, &relBack32, 4);

                SIZE_T wc = 0;
                DWORD dummyProt = 0;
                if (!WriteProcessMemory(g_state.hProc, reinterpret_cast<LPVOID>(caveAddr), cavePayload.data(), cavePayload.size(), &wc)
                    || wc != cavePayload.size()
                    || !VirtualProtectEx(g_state.hProc, reinterpret_cast<LPVOID>(caveAddr), caveAllocSize, PAGE_EXECUTE_READ, &dummyProt)) {
                    VirtualFreeEx(g_state.hProc, reinterpret_cast<LPVOID>(caveAddr), 0, MEM_RELEASE);
                    continue;
                }
                FlushInstructionCache(g_state.hProc, reinterpret_cast<LPCVOID>(caveAddr), cavePayload.size());

                sitePatch.assign(overwriteLen, 0x90);
                sitePatch[0] = 0xE9;
                int32_t relTo32 = static_cast<int32_t>(relToCave);
                std::memcpy(sitePatch.data() + 1, &relTo32, 4);
            } else {
                if (resolvedPatch.size() != overwriteLen) continue;
                sitePatch = resolvedPatch;
            }

            DWORD oldProt = 0;
            if (!VirtualProtectEx(g_state.hProc, reinterpret_cast<LPVOID>(siteAddr), overwriteLen, PAGE_EXECUTE_READWRITE, &oldProt)) {
                if (caveAddr != 0) VirtualFreeEx(g_state.hProc, reinterpret_cast<LPVOID>(caveAddr), 0, MEM_RELEASE);
                continue;
            }
            SIZE_T wr = 0;
            bool wrote = WriteProcessMemory(g_state.hProc, reinterpret_cast<LPVOID>(siteAddr), sitePatch.data(), sitePatch.size(), &wr) && wr == sitePatch.size();
            FlushInstructionCache(g_state.hProc, reinterpret_cast<LPCVOID>(siteAddr), overwriteLen);
            VirtualProtectEx(g_state.hProc, reinterpret_cast<LPVOID>(siteAddr), overwriteLen, oldProt, &oldProt);

            std::vector<uint8_t> verifyBuf(overwriteLen);
            SIZE_T rd = 0;
            if (!wrote || !ReadProcessMemory(g_state.hProc, reinterpret_cast<LPCVOID>(siteAddr), verifyBuf.data(), overwriteLen, &rd) || rd != overwriteLen || verifyBuf != sitePatch) {
                AppliedSite tmp{ siteAddr, expectedOrig, caveAddr };
                RestoreRawSite(g_state.hProc, tmp);
                continue;
            }

            applied.push_back(AppliedSite{ siteAddr, std::move(expectedOrig), caveAddr });
            break; // Matched this subGroup
        }
    }

    if (applied.empty()) {
        e.hasError = true;
        e.statusText = "未命中特征码";
        return false;
    }

    e.appliedSites = std::move(applied);
    e.active = true;
    e.hasError = false;
    e.statusText = e.appliedSites.size() > 1
        ? ("已生效 (" + std::to_string(e.appliedSites.size()) + "处)")
        : "已开启";
    return true;
}

bool TryDeploySingleCaveNode(
    const std::string& modFilter,
    const FlingCaveNode& node,
    uint64_t parentCaveBase,
    const std::unordered_map<std::string, DeployedNamedCave>& localLookup,
    DeployedNamedCave& outDeployed)
{
    for (const auto& variant : node.variants) {
        bool hasCustom = false;
        uint64_t customBase = 0;
        size_t customSize = 0;
        if (!variant.anchorCaveName.empty()) {
            auto it = localLookup.find(ToLowerAscii(variant.anchorCaveName));
            if (it != localLookup.end()) {
                hasCustom = true;
                customBase = it->second.site.siteAddr;
                customSize = static_cast<size_t>(std::clamp(variant.anchorWindowBytes > 0 ? variant.anchorWindowBytes : 0x100, 0x40, 0x10000));
            }
        }

        uint64_t hitAddr = 0;
        std::vector<uint8_t> expectedOrig, resolvedPatch;
        if (!TryMatchAndResolveFlingVariant(g_state.hProc, modFilter, variant, hasCustom, customBase, customSize, hitAddr, expectedOrig, resolvedPatch))
            continue;

        size_t overwriteLen = expectedOrig.size();
        if (overwriteLen < 5 || resolvedPatch.size() > 4096 - 5) continue;

        uint64_t siteAddr = static_cast<uint64_t>(static_cast<int64_t>(hitAddr) + variant.patchOffsetInAob);
        uint64_t caveAddr = AllocNearCaveRW(g_state.hProc, siteAddr, 4096);
        if (caveAddr == 0) continue;

        if (parentCaveBase != 0) {
            RelocatePlaceholderAddresses(resolvedPatch, parentCaveBase, variant.placeholderPageBases);
        }

        int64_t relToCave = static_cast<int64_t>(caveAddr) - static_cast<int64_t>(siteAddr + 5);
        uint64_t retAddr = siteAddr + overwriteLen;
        int64_t relBack = static_cast<int64_t>(retAddr) - static_cast<int64_t>(caveAddr + resolvedPatch.size() + 5);
        if (relToCave < INT32_MIN || relToCave > INT32_MAX || relBack < INT32_MIN || relBack > INT32_MAX) {
            VirtualFreeEx(g_state.hProc, reinterpret_cast<LPVOID>(caveAddr), 0, MEM_RELEASE);
            continue;
        }

        // Write helper payloads (e.g. +0x300 string table) while page is PAGE_READWRITE
        bool helpersOk = true;
        for (const auto& helper : node.helpers) {
            if (helper.caveOffset < static_cast<int>(resolvedPatch.size() + 5) || helper.caveOffset + static_cast<int>(helper.bytes.size()) > 4096) {
                helpersOk = false;
                break;
            }
            SIZE_T wh = 0;
            if (!WriteProcessMemory(g_state.hProc, reinterpret_cast<LPVOID>(caveAddr + static_cast<uint64_t>(helper.caveOffset)), helper.bytes.data(), helper.bytes.size(), &wh)
                || wh != helper.bytes.size()) {
                helpersOk = false;
                break;
            }
        }
        if (!helpersOk) {
            VirtualFreeEx(g_state.hProc, reinterpret_cast<LPVOID>(caveAddr), 0, MEM_RELEASE);
            continue;
        }

        std::vector<uint8_t> cavePayload(resolvedPatch.size() + 5);
        std::memcpy(cavePayload.data(), resolvedPatch.data(), resolvedPatch.size());
        cavePayload[resolvedPatch.size()] = 0xE9;
        int32_t relBack32 = static_cast<int32_t>(relBack);
        std::memcpy(cavePayload.data() + resolvedPatch.size() + 1, &relBack32, 4);

        SIZE_T wc = 0;
        DWORD dummyProt = 0;
        // FLiNG chained caves hold both executable code (low offsets) and live data slots (+0x200..+0x2FF) on the same 4KiB page
        if (!WriteProcessMemory(g_state.hProc, reinterpret_cast<LPVOID>(caveAddr), cavePayload.data(), cavePayload.size(), &wc)
            || wc != cavePayload.size()
            || !VirtualProtectEx(g_state.hProc, reinterpret_cast<LPVOID>(caveAddr), 4096, PAGE_EXECUTE_READWRITE, &dummyProt)) {
            VirtualFreeEx(g_state.hProc, reinterpret_cast<LPVOID>(caveAddr), 0, MEM_RELEASE);
            continue;
        }
        FlushInstructionCache(g_state.hProc, reinterpret_cast<LPCVOID>(caveAddr), 4096);

        std::vector<uint8_t> sitePatch(overwriteLen, 0x90);
        sitePatch[0] = 0xE9;
        int32_t relTo32 = static_cast<int32_t>(relToCave);
        std::memcpy(sitePatch.data() + 1, &relTo32, 4);

        DWORD oldProt = 0;
        if (!VirtualProtectEx(g_state.hProc, reinterpret_cast<LPVOID>(siteAddr), overwriteLen, PAGE_EXECUTE_READWRITE, &oldProt)) {
            VirtualFreeEx(g_state.hProc, reinterpret_cast<LPVOID>(caveAddr), 0, MEM_RELEASE);
            continue;
        }
        SIZE_T wr = 0;
        bool wrote = WriteProcessMemory(g_state.hProc, reinterpret_cast<LPVOID>(siteAddr), sitePatch.data(), sitePatch.size(), &wr) && wr == sitePatch.size();
        FlushInstructionCache(g_state.hProc, reinterpret_cast<LPCVOID>(siteAddr), overwriteLen);
        VirtualProtectEx(g_state.hProc, reinterpret_cast<LPVOID>(siteAddr), overwriteLen, oldProt, &oldProt);

        std::vector<uint8_t> verifyBuf(overwriteLen);
        SIZE_T rd = 0;
        if (!wrote || !ReadProcessMemory(g_state.hProc, reinterpret_cast<LPCVOID>(siteAddr), verifyBuf.data(), overwriteLen, &rd) || rd != overwriteLen || verifyBuf != sitePatch) {
            AppliedSite tmp{ siteAddr, expectedOrig, caveAddr };
            RestoreRawSite(g_state.hProc, tmp);
            continue;
        }

        outDeployed.caveName = node.caveName;
        outDeployed.site = AppliedSite{ siteAddr, std::move(expectedOrig), caveAddr };
        return true;
    }
    return false;
}

bool ApplyFlingCaveInput(SpecEntry& e) {
    if (e.caveFamilyIndices.empty() && e.caveChainBindings.empty()) {
        e.hasError = true;
        e.statusText = "缺少联锁洞定义";
        return false;
    }

    std::vector<FlingChainBinding> candidates;
    if (!e.caveChainBindings.empty()) {
        candidates = e.caveChainBindings;
    } else {
        for (int famIdx : e.caveFamilyIndices) {
            candidates.push_back(FlingChainBinding{ famIdx, e.slotOffset, e.valueKind });
        }
    }

    bool anyEncodeOk = false;
    bool slotWriteFailed = false;
    for (const auto& cand : candidates) {
        int famIdx = cand.familyIndex;
        if (famIdx < 0 || static_cast<size_t>(famIdx) >= g_state.spec.caveFamilies.size()) continue;
        const std::string& kindStr = cand.valueKind.empty() ? e.valueKind : cand.valueKind;
        std::vector<uint8_t> encoded;
        if (!EncodeScalar(kindStr, e.targetValue, encoded)) continue;
        anyEncodeOk = true;
        if (cand.slotOffset < 0 || static_cast<size_t>(cand.slotOffset) + encoded.size() > 4096) continue;

        const auto& fam = g_state.spec.caveFamilies[static_cast<size_t>(famIdx)];
        std::string candOwnerKey = ToLowerAscii(fam.ownerCaveName);
        uint64_t ownerCaveBase = 0;
        std::vector<DeployedNamedCave> newlyDeployed;

        auto existingIt = g_state.deployedNamedCaves.find(candOwnerKey);
        if (existingIt != g_state.deployedNamedCaves.end()) {
            ownerCaveBase = existingIt->second.site.caveAddr;
        } else {
            auto localLookup = g_state.deployedNamedCaves;
            bool chainOk = true;

            for (const auto& node : fam.nodes) {
                std::string nodeKey = ToLowerAscii(node.caveName);
                if (localLookup.find(nodeKey) != localLookup.end()) continue;

                uint64_t parentBase = 0;
                if (!node.relocationParentCaveName.empty()) {
                    auto pit = localLookup.find(ToLowerAscii(node.relocationParentCaveName));
                    if (pit == localLookup.end()) {
                        if (node.isOptionalSibling) { continue; }
                        chainOk = false;
                        break;
                    }
                    parentBase = pit->second.site.caveAddr;
                }

                DeployedNamedCave dep;
                if (!TryDeploySingleCaveNode(e.moduleName, node, parentBase, localLookup, dep)) {
                    if (node.isOptionalSibling) { continue; }
                    chainOk = false;
                    break;
                }
                localLookup[nodeKey] = dep;
                newlyDeployed.push_back(std::move(dep));
            }

            auto ownerIt = localLookup.find(candOwnerKey);
            if (chainOk && ownerIt != localLookup.end()) {
                ownerCaveBase = ownerIt->second.site.caveAddr;
            }
        }

        if (ownerCaveBase != 0) {
            uint64_t slotAddr = ownerCaveBase + static_cast<uint64_t>(cand.slotOffset);
            SIZE_T wr = 0;
            std::vector<uint8_t> rb(encoded.size());
            SIZE_T rd = 0;
            bool slotOk = WriteProcessMemory(g_state.hProc, reinterpret_cast<LPVOID>(slotAddr), encoded.data(), encoded.size(), &wr)
                && wr == encoded.size()
                && ReadProcessMemory(g_state.hProc, reinterpret_cast<LPCVOID>(slotAddr), rb.data(), rb.size(), &rd)
                && rd == rb.size()
                && rb == encoded;
            if (slotOk) {
                for (const auto& d : newlyDeployed) {
                    std::string k = ToLowerAscii(d.caveName);
                    if (g_state.deployedNamedCaves.find(k) == g_state.deployedNamedCaves.end()) {
                        g_state.deployedNamedCaves[k] = d;
                        g_state.deployedNamedCaveOrder.push_back(k);
                    }
                }
                bool isZero = true;
                for (uint8_t b : encoded) { if (b != 0) { isZero = false; break; } }
                e.activeOwnerCaveKey = candOwnerKey;
                e.activeSlotOffset = cand.slotOffset;
                e.encodedScalar = std::move(encoded);
                e.active = !isZero;
                e.hasError = false;
                e.statusText = isZero ? "已清零暂停" : ("已设 " + e.targetValue);
                return true;
            }
            slotWriteFailed = true;
        }

        // Atomic rollback of partial or slot-write-failed caves
        for (int i = static_cast<int>(newlyDeployed.size()) - 1; i >= 0; --i) {
            RestoreRawSite(g_state.hProc, newlyDeployed[static_cast<size_t>(i)].site);
        }
    }

    e.hasError = true;
    if (!anyEncodeOk) e.statusText = "数值格式无效";
    else if (slotWriteFailed) e.statusText = "槽位写入或回读校验失败";
    else e.statusText = "未命中联锁洞";
    return false;
}

bool RestoreEntryPatch(HANDLE hProc, SpecEntry& e) {
    if (!e.active && e.appliedSites.empty() && e.patchedAddr == 0) return true;
    bool ok = true;
    std::vector<AppliedSite> remainingSites;
    for (int i = static_cast<int>(e.appliedSites.size()) - 1; i >= 0; --i) {
        if (!RestoreRawSite(hProc, e.appliedSites[static_cast<size_t>(i)])) {
            ok = false;
            remainingSites.push_back(e.appliedSites[static_cast<size_t>(i)]);
        }
    }
    std::reverse(remainingSites.begin(), remainingSites.end());
    e.appliedSites = std::move(remainingSites);

    bool mainRestored = true;
    if (e.patchedAddr != 0 && !e.originalBytes.empty()) {
        AppliedSite s{ e.patchedAddr, e.originalBytes, e.caveAddr };
        if (!RestoreRawSite(hProc, s)) {
            ok = false;
            mainRestored = false;
        }
    }
    if (mainRestored) {
        e.patchedAddr = 0;
        e.originalBytes.clear();
        e.caveAddr = 0;
    }
    if (ok) {
        e.active = false;
        e.hasError = false;
        e.statusText = "已还原";
    } else {
        e.active = true;
        e.hasError = true;
        e.statusText = "还原失败(保留回滚)";
    }
    return ok;
}

void RestoreAllDeployedNamedCaves() {
    for (int i = static_cast<int>(g_state.deployedNamedCaveOrder.size()) - 1; i >= 0; --i) {
        const std::string& key = g_state.deployedNamedCaveOrder[static_cast<size_t>(i)];
        auto it = g_state.deployedNamedCaves.find(key);
        if (it != g_state.deployedNamedCaves.end()) {
            RestoreRawSite(g_state.hProc, it->second.site);
        }
    }
    g_state.deployedNamedCaves.clear();
    g_state.deployedNamedCaveOrder.clear();
}

// ---------------- Scheme B Probe Bridge ----------------

bool ReadLineFromPipe(HANDLE hRd, std::string& outLine, DWORD timeoutMs) {
    outLine.clear();
    if (!hRd) return false;
    ULONGLONG deadline = GetTickCount64() + timeoutMs;
    while (GetTickCount64() < deadline) {
        DWORD avail = 0;
        if (!PeekNamedPipe(hRd, nullptr, 0, nullptr, &avail, nullptr)) return false;
        if (avail == 0) {
            if (g_state.hProbeProc && !IsProcessAlive(g_state.hProbeProc)) return !outLine.empty();
            Sleep(10);
            continue;
        }
        char ch = 0;
        DWORD rd = 0;
        if (!ReadFile(hRd, &ch, 1, &rd, nullptr) || rd == 0) break;
        if (ch == '\n') return true;
        if (ch != '\r') outLine.push_back(ch);
    }
    return !outLine.empty();
}

void ParseBridgeReply(const std::string& line, bool& outOk, std::string& outMsg) {
    outOk = false;
    outMsg.clear();
    if (line.find("\"ok\":true") != std::string::npos) outOk = true;
    size_t pos = line.find("\"message\":\"");
    if (pos != std::string::npos) {
        pos += 11;
        while (pos < line.size()) {
            char c = line[pos++];
            if (c == '"') break;
            if (c == '\\' && pos < line.size()) {
                char e = line[pos++];
                if (e == '"' || e == '\\' || e == '/') outMsg.push_back(e);
                else if (e == 'u' && pos + 4 <= line.size()) {
                    unsigned int cp = 0;
                    for (int k = 0; k < 4; ++k) {
                        char h = line[pos++];
                        cp <<= 4;
                        if (h >= '0' && h <= '9') cp |= static_cast<unsigned int>(h - '0');
                        else if (h >= 'a' && h <= 'f') cp |= static_cast<unsigned int>(h - 'a' + 10);
                        else if (h >= 'A' && h <= 'F') cp |= static_cast<unsigned int>(h - 'A' + 10);
                    }
                    if (cp < 0x80) outMsg.push_back(static_cast<char>(cp));
                    else if (cp < 0x800) {
                        outMsg.push_back(static_cast<char>(0xC0 | (cp >> 6)));
                        outMsg.push_back(static_cast<char>(0x80 | (cp & 0x3F)));
                    } else {
                        outMsg.push_back(static_cast<char>(0xE0 | (cp >> 12)));
                        outMsg.push_back(static_cast<char>(0x80 | ((cp >> 6) & 0x3F)));
                        outMsg.push_back(static_cast<char>(0x80 | (cp & 0x3F)));
                    }
                } else {
                    outMsg.push_back(e);
                }
            } else {
                outMsg.push_back(c);
            }
        }
    }
}

void SendProbeBridgeCommand(const std::string& jsonLine) {
    if (!g_state.hProbeStdinWr) return;
    std::string line = jsonLine + "\n";
    DWORD wr = 0;
    WriteFile(g_state.hProbeStdinWr, line.data(), static_cast<DWORD>(line.size()), &wr, nullptr);
}

bool SendProbeBridgeAndWait(const std::string& jsonLine, bool& outOk, std::string& outMsg, DWORD timeoutMs = 15000) {
    outOk = false;
    outMsg.clear();
    if (!g_state.hProbeStdinWr || !g_state.hProbeStdoutRd) return false;
    SendProbeBridgeCommand(jsonLine);
    std::string reply;
    if (!ReadLineFromPipe(g_state.hProbeStdoutRd, reply, timeoutMs)) return false;
    ParseBridgeReply(reply, outOk, outMsg);
    return true;
}

void StartSchemeBProbeIfPresent(DWORD pid) {
    if (g_state.hProbeProc && IsProcessAlive(g_state.hProbeProc)) return;
    // Close any stale handles from a previously exited probe before respawning.
    if (g_state.hProbeStdinWr) { CloseHandle(g_state.hProbeStdinWr); g_state.hProbeStdinWr = nullptr; }
    if (g_state.hProbeStdoutRd) { CloseHandle(g_state.hProbeStdoutRd); g_state.hProbeStdoutRd = nullptr; }
    if (g_state.hProbeProc) { CloseHandle(g_state.hProbeProc); g_state.hProbeProc = nullptr; }
    wchar_t selfPath[MAX_PATH] = {};
    if (GetModuleFileNameW(nullptr, selfPath, MAX_PATH) == 0) return;
    std::wstring dir(selfPath);
    size_t slash = dir.find_last_of(L"\\/");
    if (slash == std::wstring::npos) return;
    std::wstring baseDir = dir.substr(0, slash + 1);
    std::wstring probeExe = baseDir + L"engine\\CheatL.GodotProbe.exe";
    if (GetFileAttributesW(probeExe.c_str()) == INVALID_FILE_ATTRIBUTES) return;
    std::wstring specPath = baseDir + L"trainer-spec.json";

    SECURITY_ATTRIBUTES sa = { sizeof(sa), nullptr, TRUE };
    HANDLE hInRd = nullptr, hInWr = nullptr;
    HANDLE hOutRd = nullptr, hOutWr = nullptr;
    if (!CreatePipe(&hInRd, &hInWr, &sa, 0)) return;
    if (!CreatePipe(&hOutRd, &hOutWr, &sa, 0)) { CloseHandle(hInRd); CloseHandle(hInWr); return; }
    SetHandleInformation(hInWr, HANDLE_FLAG_INHERIT, 0);
    SetHandleInformation(hOutRd, HANDLE_FLAG_INHERIT, 0);

    STARTUPINFOW si = {};
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW;
    si.wShowWindow = SW_HIDE;
    si.hStdInput = hInRd;
    si.hStdOutput = hOutWr;
    si.hStdError = GetStdHandle(STD_ERROR_HANDLE);

    PROCESS_INFORMATION pi = {};
    std::wstring cmd = L"\"" + probeExe + L"\" --standalone-bridge " + std::to_wstring(pid) + L" \"" + specPath + L"\"";
    std::vector<wchar_t> cmdBuf(cmd.begin(), cmd.end());
    cmdBuf.push_back(L'\0');

    if (CreateProcessW(nullptr, cmdBuf.data(), nullptr, nullptr, TRUE, CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi)) {
        CloseHandle(pi.hThread);
        g_state.hProbeProc = pi.hProcess;
        g_state.hProbeStdinWr = hInWr;
        g_state.hProbeStdoutRd = hOutRd;
        CloseHandle(hInRd);
        CloseHandle(hOutWr);
        std::string readyLine;
        ReadLineFromPipe(g_state.hProbeStdoutRd, readyLine, 12000);
    } else {
        CloseHandle(hInWr);
        CloseHandle(hOutRd);
        CloseHandle(hInRd);
        CloseHandle(hOutWr);
    }
}

void StopSchemeBProbe() {
    if (g_state.hProbeStdinWr) {
        bool ok = false;
        std::string msg;
        SendProbeBridgeAndWait("{\"action\":\"tp_restore_all\"}", ok, msg, 2500);
        SendProbeBridgeCommand("{\"action\":\"quit\"}");
        CloseHandle(g_state.hProbeStdinWr);
        g_state.hProbeStdinWr = nullptr;
    }
    if (g_state.hProbeStdoutRd) {
        CloseHandle(g_state.hProbeStdoutRd);
        g_state.hProbeStdoutRd = nullptr;
    }
    if (g_state.hProbeProc) {
        if (WaitForSingleObject(g_state.hProbeProc, 1800) != WAIT_OBJECT_0) {
            TerminateProcess(g_state.hProbeProc, 0);
        }
        CloseHandle(g_state.hProbeProc);
        g_state.hProbeProc = nullptr;
    }
}

// ---------------- Unified Entry Operations ----------------

bool EnableEntry(SpecEntry& e) {
    if (!g_state.hProc || !IsProcessAlive(g_state.hProc)) {
        e.hasError = true;
        e.statusText = "等待游戏进程";
        return false;
    }
    if (e.active && !IsNumericInputEntry(e)) return true;

    if (e.kind == "fling_multi_switch") {
        return EnableFlingMultiSwitch(e);
    }

    if (e.kind == "fling_cave_input") {
        return ApplyFlingCaveInput(e);
    }

    if (e.kind == "pointer_scalar") {
        if (!EncodeScalar(e.valueKind, e.targetValue, e.encodedScalar)) {
            e.hasError = true;
            e.statusText = "目标值无效";
            return false;
        }
        uint64_t addr = 0;
        if (!ResolvePointerChain(g_state.hProc, g_state.modules, e, addr)) {
            e.hasError = true;
            e.statusText = "指针链未就绪";
            return false;
        }
        SIZE_T wr = 0;
        if (!WriteProcessMemory(g_state.hProc, reinterpret_cast<LPVOID>(addr), e.encodedScalar.data(), e.encodedScalar.size(), &wr)
            || wr != e.encodedScalar.size()) {
            e.hasError = true;
            e.statusText = "写入失败(需权限)";
            return false;
        }
        e.active = true;
        e.hasError = false;
        e.statusText = "已锁定 " + e.targetValue;
        return true;
    }

    if (e.kind == "engine_field") {
        StartSchemeBProbeIfPresent(g_state.pid);
        if (!g_state.hProbeStdinWr) {
            e.hasError = true;
            e.statusText = "需方案B探针";
            return false;
        }
        std::string cmd = "{\"action\":\"lock\",\"field\":\"" + JsonEscape(e.engineFieldName)
            + "\",\"type\":\"" + JsonEscape(e.engineFieldType)
            + "\",\"value\":\"" + JsonEscape(e.targetValue) + "\"}";
        bool ok = false;
        std::string msg;
        if (SendProbeBridgeAndWait(cmd, ok, msg)) {
            e.active = ok;
            e.hasError = !ok;
            e.statusText = ok ? (IsNumericInputEntry(e) ? ("已设 " + e.targetValue) : "探针已生效") : (msg.empty() ? "探针写入失败" : msg);
            return ok;
        }
        e.hasError = true;
        e.statusText = "探针无响应";
        return false;
    }

    if (e.kind == "third_party_switch") {
        StartSchemeBProbeIfPresent(g_state.pid);
        if (!g_state.hProbeStdinWr) {
            e.hasError = true;
            e.statusText = "需方案B探针";
            return false;
        }
        std::string cmd = "{\"action\":\"tp_enable\",\"id\":\"" + JsonEscape(e.id) + "\"}";
        bool ok = false;
        std::string msg;
        if (SendProbeBridgeAndWait(cmd, ok, msg)) {
            e.active = ok;
            e.hasError = !ok;
            e.statusText = ok ? "已开启" : (msg.empty() ? "未命中特征码" : msg);
            return ok;
        }
        e.hasError = true;
        e.statusText = "探针无响应";
        return false;
    }

    if (e.kind == "third_party_cave_input") {
        StartSchemeBProbeIfPresent(g_state.pid);
        if (!g_state.hProbeStdinWr) {
            e.hasError = true;
            e.statusText = "需方案B探针";
            return false;
        }
        std::string cmd = "{\"action\":\"tp_cave_input\",\"id\":\"" + JsonEscape(e.id)
            + "\",\"value\":\"" + JsonEscape(e.targetValue) + "\"}";
        bool ok = false;
        std::string msg;
        if (SendProbeBridgeAndWait(cmd, ok, msg)) {
            bool isZero = (e.targetValue == "0");
            e.active = ok && !isZero;
            e.hasError = !ok;
            e.statusText = ok ? (isZero ? "已清零暂停" : ("已设 " + e.targetValue)) : (msg.empty() ? "未命中联锁洞" : msg);
            return ok;
        }
        e.hasError = true;
        e.statusText = "探针无响应";
        return false;
    }

    if (e.kind == "aob_patch" || e.kind == "aob_cave") {
        AobPattern pat;
        if (!ParseAob(e.aobPattern, pat)) {
            e.hasError = true;
            e.statusText = "特征码无效";
            return false;
        }
        auto hits = FindAobInProcess(g_state.hProc, g_state.modules, e.moduleName, pat, false);
        if (hits.empty()) {
            hits = FindAobInProcess(g_state.hProc, g_state.modules, "", pat, true);
        }
        if (hits.empty()) {
            e.hasError = true;
            e.statusText = "未命中特征码";
            return false;
        }
        if (hits.size() > 1) {
            e.hasError = true;
            e.statusText = "多处命中已拒写";
            return false;
        }
        uint64_t site = static_cast<uint64_t>(static_cast<int64_t>(hits[0]) + e.patchOffset);
        size_t patchLen = e.patchBytes.size();
        if (patchLen == 0) {
            e.hasError = true;
            e.statusText = "补丁字节为空";
            return false;
        }
        std::vector<uint8_t> orig(patchLen);
        SIZE_T rd = 0;
        if (!ReadProcessMemory(g_state.hProc, reinterpret_cast<LPCVOID>(site), orig.data(), patchLen, &rd) || rd != patchLen) {
            e.hasError = true;
            e.statusText = "无法读取原指令";
            return false;
        }

        uint64_t cave = 0;
        std::vector<uint8_t> siteWrite = e.patchBytes;
        if (e.kind == "aob_cave" && !e.caveBytes.empty()) {
            if (patchLen < 5) {
                e.hasError = true;
                e.statusText = "代码洞覆盖字节不足5B";
                return false;
            }
            size_t caveAllocSize = std::max<size_t>(4096, e.caveBytes.size());
            cave = AllocNearCaveRW(g_state.hProc, site, caveAllocSize);
            if (cave == 0) {
                e.hasError = true;
                e.statusText = "代码洞分配失败";
                return false;
            }
            int64_t jmpRel64 = static_cast<int64_t>(cave) - static_cast<int64_t>(site + 5);
            if (jmpRel64 < INT32_MIN || jmpRel64 > INT32_MAX) {
                VirtualFreeEx(g_state.hProc, reinterpret_cast<LPVOID>(cave), 0, MEM_RELEASE);
                e.hasError = true;
                e.statusText = "代码洞超出2GB跳转范围";
                return false;
            }
            std::vector<uint8_t> caveCopy = e.caveBytes;
            if (e.caveReturnRelOffset >= 0
                && static_cast<size_t>(e.caveReturnRelOffset) <= caveCopy.size()
                && caveCopy.size() - static_cast<size_t>(e.caveReturnRelOffset) >= 4) {
                uint64_t retAddr = site + patchLen;
                uint64_t jmpEnd = cave + static_cast<uint64_t>(e.caveReturnRelOffset) + 4;
                int64_t retRel64 = static_cast<int64_t>(retAddr) - static_cast<int64_t>(jmpEnd);
                if (retRel64 < INT32_MIN || retRel64 > INT32_MAX) {
                    VirtualFreeEx(g_state.hProc, reinterpret_cast<LPVOID>(cave), 0, MEM_RELEASE);
                    e.hasError = true;
                    e.statusText = "回跳偏移超出2GB范围";
                    return false;
                }
                int32_t retRel = static_cast<int32_t>(retRel64);
                std::memcpy(caveCopy.data() + e.caveReturnRelOffset, &retRel, 4);
            }
            SIZE_T wc = 0;
            DWORD dummyProt = 0;
            if (!WriteProcessMemory(g_state.hProc, reinterpret_cast<LPVOID>(cave), caveCopy.data(), caveCopy.size(), &wc)
                || wc != caveCopy.size()
                || !VirtualProtectEx(g_state.hProc, reinterpret_cast<LPVOID>(cave), caveAllocSize, PAGE_EXECUTE_READ, &dummyProt)) {
                VirtualFreeEx(g_state.hProc, reinterpret_cast<LPVOID>(cave), 0, MEM_RELEASE);
                e.hasError = true;
                e.statusText = "写入代码洞失败";
                return false;
            }
            FlushInstructionCache(g_state.hProc, reinterpret_cast<LPCVOID>(cave), caveCopy.size());
            int32_t jmpRel = static_cast<int32_t>(jmpRel64);
            siteWrite.assign(patchLen, 0x90);
            siteWrite[0] = 0xE9;
            std::memcpy(siteWrite.data() + 1, &jmpRel, 4);
        }

        DWORD oldProt = 0;
        if (!VirtualProtectEx(g_state.hProc, reinterpret_cast<LPVOID>(site), patchLen, PAGE_EXECUTE_READWRITE, &oldProt)) {
            if (cave != 0) VirtualFreeEx(g_state.hProc, reinterpret_cast<LPVOID>(cave), 0, MEM_RELEASE);
            e.hasError = true;
            e.statusText = "修改页属性失败";
            return false;
        }
        SIZE_T wr = 0;
        bool wrote = WriteProcessMemory(g_state.hProc, reinterpret_cast<LPVOID>(site), siteWrite.data(), patchLen, &wr) && wr == patchLen;
        FlushInstructionCache(g_state.hProc, reinterpret_cast<LPCVOID>(site), patchLen);
        VirtualProtectEx(g_state.hProc, reinterpret_cast<LPVOID>(site), patchLen, oldProt, &oldProt);
        if (!wrote) {
            if (cave != 0) VirtualFreeEx(g_state.hProc, reinterpret_cast<LPVOID>(cave), 0, MEM_RELEASE);
            e.hasError = true;
            e.statusText = "写入补丁失败";
            return false;
        }
        e.active = true;
        e.hasError = false;
        e.patchedAddr = site;
        e.originalBytes = std::move(orig);
        e.caveAddr = cave;
        e.statusText = "已开启";
        return true;
    }

    e.hasError = true;
    e.statusText = "不支持的类型";
    return false;
}

void DisableEntry(SpecEntry& e) {
    if (!e.active && e.appliedSites.empty() && e.patchedAddr == 0) return;
    if (e.kind == "fling_cave_input") {
        if (g_state.hProc && IsProcessAlive(g_state.hProc) && !e.activeOwnerCaveKey.empty()) {
            auto it = g_state.deployedNamedCaves.find(e.activeOwnerCaveKey);
            if (it != g_state.deployedNamedCaves.end()) {
                int off = e.activeSlotOffset >= 0 ? e.activeSlotOffset : e.slotOffset;
                size_t len = e.encodedScalar.empty() ? 4 : e.encodedScalar.size();
                if (off >= 0 && static_cast<size_t>(off) + len <= 4096) {
                    std::vector<uint8_t> zeros(len, 0);
                    SIZE_T wr = 0;
                    WriteProcessMemory(g_state.hProc, reinterpret_cast<LPVOID>(it->second.site.caveAddr + static_cast<uint64_t>(off)), zeros.data(), zeros.size(), &wr);
                }
            }
        }
        e.active = false;
        e.hasError = false;
        e.statusText = "已清零暂停";
        return;
    }
    if (e.kind == "engine_field") {
        bool ok = false;
        std::string msg;
        SendProbeBridgeAndWait("{\"action\":\"unlock\",\"field\":\"" + JsonEscape(e.engineFieldName) + "\"}", ok, msg, 4000);
        e.active = false;
        e.hasError = false;
        e.statusText = "已关闭";
        return;
    }
    if (e.kind == "third_party_switch" || e.kind == "third_party_cave_input") {
        bool ok = false;
        std::string msg;
        SendProbeBridgeAndWait("{\"action\":\"tp_disable\",\"id\":\"" + JsonEscape(e.id) + "\"}", ok, msg, 4000);
        e.active = false;
        e.hasError = false;
        e.statusText = "已还原";
        return;
    }
    if (e.kind == "pointer_scalar") {
        e.active = false;
        e.hasError = false;
        e.statusText = "已解除";
        return;
    }
    RestoreEntryPatch(g_state.hProc, e);
}

void RestoreAll() {
    for (auto& e : g_state.spec.entries) {
        DisableEntry(e);
    }
    RestoreAllDeployedNamedCaves();
    StopSchemeBProbe();
}

void PulseLocks() {
    if (!g_state.hProc || !IsProcessAlive(g_state.hProc)) return;
    for (auto& e : g_state.spec.entries) {
        if (!e.active || e.kind != "pointer_scalar" || e.encodedScalar.empty()) continue;
        uint64_t addr = 0;
        if (ResolvePointerChain(g_state.hProc, g_state.modules, e, addr)) {
            SIZE_T wr = 0;
            WriteProcessMemory(g_state.hProc, reinterpret_cast<LPVOID>(addr), e.encodedScalar.data(), e.encodedScalar.size(), &wr);
        }
    }
}

void AttachOrMaintainProcess() {
    if (g_state.hProc) {
        if (IsProcessAlive(g_state.hProc)) return;
        RestoreAll();
        CloseHandle(g_state.hProc);
        g_state.hProc = nullptr;
        g_state.pid = 0;
        g_state.modules.clear();
    }
    DWORD pid = FindProcessByName(g_state.spec.processName);
    if (pid != 0) {
        HANDLE h = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE | PROCESS_QUERY_INFORMATION, FALSE, pid);
        if (h) {
            BOOL isWow64 = FALSE;
            if (IsWow64Process(h, &isWow64) && isWow64) {
                CloseHandle(h);
                return;
            }
            g_state.pid = pid;
            g_state.hProc = h;
            RefreshModules(pid, g_state.modules);
        }
    }
}

// ---------------- Minimalist High-Tech DPI-Crisp GDI+ UI ----------------

// Logical pixel layout constants (auto-scaled by g_dpi / 96)
constexpr int kWinLogicalW = 660;
constexpr int kHeaderLogicalH = 114;
constexpr int kFooterLogicalH = 28;
constexpr int kPadX = 18;
constexpr int kRowH = 44;
constexpr int kRowGap = 8;
constexpr int kRowStride = kRowH + kRowGap;
constexpr int kScrollbarW = 10;

struct UiHitRects {
    RECT disableAll = {};
    RECT keyMode = {};
    RECT listViewport = {};
    RECT scrollTrack = {};
    RECT scrollThumb = {};
};

UiHitRects ComputeLayoutRects(int clientW, int clientH) {
    UiHitRects r;
    int padX = S(kPadX);
    int hdrH = S(kHeaderLogicalH);
    int ftrH = S(kFooterLogicalH);
    int sbW = S(kScrollbarW);

    r.disableAll = { clientW - padX - S(138), S(18), clientW - padX, S(46) };
    r.keyMode = { clientW - padX - S(182), S(62), clientW - padX, S(90) };
    r.listViewport = { 0, hdrH, clientW, std::max(hdrH + S(40), clientH - ftrH) };
    r.scrollTrack = { clientW - sbW - S(4), hdrH + S(8), clientW - S(4), r.listViewport.bottom - S(8) };

    int totalListH = static_cast<int>(g_state.spec.entries.size()) * S(kRowStride) + S(12);
    int viewH = r.listViewport.bottom - r.listViewport.top;
    g_state.maxScrollY = std::max(0, totalListH - viewH);
    g_state.scrollY = std::clamp(g_state.scrollY, 0, g_state.maxScrollY);

    if (g_state.maxScrollY > 0 && r.scrollTrack.bottom > r.scrollTrack.top + S(20)) {
        int trackH = r.scrollTrack.bottom - r.scrollTrack.top;
        int thumbH = std::max(S(32), MulDiv(trackH, viewH, totalListH));
        int thumbTop = r.scrollTrack.top + MulDiv(trackH - thumbH, g_state.scrollY, g_state.maxScrollY);
        r.scrollThumb = { r.scrollTrack.left + S(2), thumbTop, r.scrollTrack.right - S(2), thumbTop + thumbH };
    }
    return r;
}

RECT GetRowCardRect(size_t idx, int clientW) {
    int padX = S(kPadX);
    int rightMargin = (g_state.maxScrollY > 0) ? S(kPadX + kScrollbarW + 6) : padX;
    int top = S(kHeaderLogicalH) + S(10) + static_cast<int>(idx) * S(kRowStride) - g_state.scrollY;
    return { padX, top, clientW - rightMargin, top + S(kRowH) };
}

RECT GetRowApplyBtnRect(const RECT& card) {
    int btnW = S(58);
    int btnH = S(26);
    int rightPad = S(10);
    int cy = (card.top + card.bottom) / 2;
    return { card.right - rightPad - btnW, cy - btnH / 2, card.right - rightPad, cy + btnH / 2 };
}

RECT GetRowEditBoxRect(const RECT& card) {
    RECT applyRc = GetRowApplyBtnRect(card);
    int editW = S(96);
    int editH = S(26);
    int gap = S(8);
    int cy = (card.top + card.bottom) / 2;
    return { applyRc.left - gap - editW, cy - editH / 2, applyRc.left - gap, cy + editH / 2 };
}

void SyncEditControlPositions(HWND hwnd) {
    if (!hwnd || g_itemEdits.empty()) return;
    RECT cli = {};
    GetClientRect(hwnd, &cli);
    UiHitRects lay = ComputeLayoutRects(cli.right, cli.bottom);

    HDWP hdwp = BeginDeferWindowPos(static_cast<int>(g_itemEdits.size()));
    for (size_t i = 0; i < g_itemEdits.size(); ++i) {
        HWND ed = g_itemEdits[i];
        if (!ed) continue;
        RECT card = GetRowCardRect(i, cli.right);
        RECT er = GetRowEditBoxRect(card);
        bool visible = (er.top >= lay.listViewport.top + S(2)) && (er.bottom <= lay.listViewport.bottom - S(2));
        if (visible) {
            // Inset inside custom-painted border
            int insetX = S(6);
            int insetY = S(4);
            int edW = std::max<int>(S(24), static_cast<int>(er.right - er.left) - insetX * 2);
            int edH = std::max<int>(S(14), static_cast<int>(er.bottom - er.top) - insetY * 2);
            UINT flags = SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW;
            if (hdwp) {
                hdwp = DeferWindowPos(hdwp, ed, nullptr, er.left + insetX, er.top + insetY, edW, edH, flags);
            } else {
                SetWindowPos(ed, nullptr, er.left + insetX, er.top + insetY, edW, edH, flags);
            }
        } else {
            if (hdwp) {
                hdwp = DeferWindowPos(hdwp, ed, nullptr, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_HIDEWINDOW);
            } else {
                ShowWindow(ed, SW_HIDE);
            }
        }
    }
    if (hdwp) EndDeferWindowPos(hdwp);
}

void AddRoundedRectPath(Gdiplus::GraphicsPath& path, float x, float y, float w, float h, float r) {
    float d = std::min(r * 2.0f, std::min(w, h));
    if (d <= 0.5f) {
        path.AddRectangle(Gdiplus::RectF(x, y, w, h));
        return;
    }
    path.AddArc(x, y, d, d, 180.0f, 90.0f);
    path.AddArc(x + w - d, y, d, d, 270.0f, 90.0f);
    path.AddArc(x + w - d, y + h - d, d, d, 0.0f, 90.0f);
    path.AddArc(x, y + h - d, d, d, 90.0f, 90.0f);
    path.CloseFigure();
}

void FillRoundRect(Gdiplus::Graphics& g, float x, float y, float w, float h, float r, const Gdiplus::Brush& brush) {
    Gdiplus::GraphicsPath path;
    AddRoundedRectPath(path, x, y, w, h, r);
    g.FillPath(&brush, &path);
}

void DrawRoundRect(Gdiplus::Graphics& g, float x, float y, float w, float h, float r, const Gdiplus::Pen& pen) {
    Gdiplus::GraphicsPath path;
    AddRoundedRectPath(path, x, y, w, h, r);
    g.DrawPath(&pen, &path);
}

void RenderUiFrame(Gdiplus::Graphics& g, int width, int height, bool drawInlineEditTextForPreview) {
    g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
    g.SetTextRenderingHint(Gdiplus::TextRenderingHintClearTypeGridFit);
    g.SetPixelOffsetMode(Gdiplus::PixelOffsetModeHighQuality);

    UiHitRects lay = ComputeLayoutRects(width, height);
    bool attached = (g_state.hProc && IsProcessAlive(g_state.hProc));

    // Palette: Obsidian Tech Dark + Cyber Teal/Cyan
    const Gdiplus::Color colCanvas(255, 11, 15, 23);
    const Gdiplus::Color colHeader(255, 15, 21, 33);
    const Gdiplus::Color colBorder(255, 33, 45, 66);
    const Gdiplus::Color colCardIdle(255, 20, 27, 40);
    const Gdiplus::Color colCardHover(255, 26, 36, 54);
    const Gdiplus::Color colCardActive(255, 15, 39, 44);
    const Gdiplus::Color colBorderHover(255, 52, 74, 108);
    const Gdiplus::Color colAccentTeal(255, 0, 224, 180);
    const Gdiplus::Color colAccentBlue(255, 45, 126, 255);
    const Gdiplus::Color colAccentCyan(255, 102, 217, 255);
    const Gdiplus::Color colTextPrimary(255, 238, 244, 252);
    const Gdiplus::Color colTextMuted(255, 128, 147, 174);
    const Gdiplus::Color colWarnAmber(255, 245, 185, 81);
    const Gdiplus::Color colErrRed(255, 255, 107, 122);

    // 1. Canvas background
    Gdiplus::SolidBrush brCanvas(colCanvas);
    g.FillRectangle(&brCanvas, 0, 0, width, height);

    // 2. Fixed Header surface + subtle top tech accent bar
    Gdiplus::SolidBrush brHeader(colHeader);
    g.FillRectangle(&brHeader, 0, 0, width, S(kHeaderLogicalH));

    Gdiplus::LinearGradientBrush brTopAccent(
        Gdiplus::PointF(0.0f, 0.0f), Gdiplus::PointF(static_cast<float>(width), 0.0f),
        colAccentTeal, colAccentBlue);
    g.FillRectangle(&brTopAccent, 0.0f, 0.0f, static_cast<float>(width), SF(2.5f));

    Gdiplus::Pen penDivider(colBorder, SF(1.0f));
    g.DrawLine(&penDivider, 0, S(kHeaderLogicalH) - 1, width, S(kHeaderLogicalH) - 1);

    // Fonts (pixel-sized scaled by DPI)
    Gdiplus::FontFamily ffUi(L"Microsoft YaHei UI");
    Gdiplus::FontFamily ffMono(L"Consolas");
    Gdiplus::Font fTitle(&ffUi, SF(19.0f), Gdiplus::FontStyleBold, Gdiplus::UnitPixel);
    Gdiplus::Font fSubtitle(&ffUi, SF(12.0f), Gdiplus::FontStyleRegular, Gdiplus::UnitPixel);
    Gdiplus::Font fBadge(&ffUi, SF(11.0f), Gdiplus::FontStyleBold, Gdiplus::UnitPixel);
    Gdiplus::Font fKey(&ffMono, SF(11.5f), Gdiplus::FontStyleBold, Gdiplus::UnitPixel);
    Gdiplus::Font fRowTitle(&ffUi, SF(13.5f), Gdiplus::FontStyleRegular, Gdiplus::UnitPixel);
    Gdiplus::Font fStatus(&ffUi, SF(11.5f), Gdiplus::FontStyleRegular, Gdiplus::UnitPixel);
    Gdiplus::Font fBtn(&ffUi, SF(12.0f), Gdiplus::FontStyleBold, Gdiplus::UnitPixel);

    Gdiplus::StringFormat sfLeft;
    sfLeft.SetAlignment(Gdiplus::StringAlignmentNear);
    sfLeft.SetLineAlignment(Gdiplus::StringAlignmentCenter);
    sfLeft.SetTrimming(Gdiplus::StringTrimmingEllipsisCharacter);
    sfLeft.SetFormatFlags(Gdiplus::StringFormatFlagsNoWrap);

    Gdiplus::StringFormat sfCenter;
    sfCenter.SetAlignment(Gdiplus::StringAlignmentCenter);
    sfCenter.SetLineAlignment(Gdiplus::StringAlignmentCenter);
    sfCenter.SetFormatFlags(Gdiplus::StringFormatFlagsNoWrap);

    Gdiplus::StringFormat sfRight;
    sfRight.SetAlignment(Gdiplus::StringAlignmentFar);
    sfRight.SetLineAlignment(Gdiplus::StringAlignmentCenter);
    sfRight.SetTrimming(Gdiplus::StringTrimmingEllipsisCharacter);
    sfRight.SetFormatFlags(Gdiplus::StringFormatFlagsNoWrap);

    // Title + TTC brand pill + Mode badge pill
    Gdiplus::SolidBrush brWhite(colTextPrimary);
    Gdiplus::SolidBrush brMuted(colTextMuted);
    // Compact crisp "TTC" tech emblem pill on the left of the game title
    Gdiplus::RectF ttcRc(SF(kPadX), SF(17), SF(42), SF(22));
    Gdiplus::LinearGradientBrush brTtcFill(
        Gdiplus::PointF(ttcRc.X, ttcRc.Y), Gdiplus::PointF(ttcRc.X + ttcRc.Width, ttcRc.Y + ttcRc.Height),
        Gdiplus::Color(255, 168, 112, 250), Gdiplus::Color(255, 70, 24, 140));
    FillRoundRect(g, ttcRc.X, ttcRc.Y, ttcRc.Width, ttcRc.Height, SF(6), brTtcFill);
    Gdiplus::SolidBrush brTtcTxt(Gdiplus::Color(255, 246, 242, 255));
    g.DrawString(L"TTC", -1, &fBtn, ttcRc, &sfCenter, &brTtcTxt);

    float titleX = ttcRc.X + ttcRc.Width + SF(10);
    std::wstring titleW = Utf8ToWide(g_state.spec.gameTitle.empty() ? "TTC 独立修改器" : g_state.spec.gameTitle);
    Gdiplus::RectF titleRc(titleX, SF(14), static_cast<float>(lay.disableAll.left) - titleX - SF(94), SF(28));
    g.DrawString(titleW.c_str(), -1, &fTitle, titleRc, &sfLeft, &brWhite);

    // Measure title width to place mode badge cleanly next to it
    Gdiplus::RectF measuredTitle;
    g.MeasureString(titleW.c_str(), -1, &fTitle, Gdiplus::PointF(0, 0), &measuredTitle);
    float badgeX = std::min(titleX + measuredTitle.Width + SF(10), static_cast<float>(lay.disableAll.left - S(90)));
    bool isPortable = (g_state.spec.mode == "portable_probe");
    std::wstring modeTag = isPortable ? L"便携探针" : L"单文件原生";
    Gdiplus::RectF badgeRc(badgeX, SF(18), SF(78), SF(20));
    Gdiplus::SolidBrush brBadgeFill(isPortable ? Gdiplus::Color(255, 22, 37, 62) : Gdiplus::Color(255, 13, 44, 46));
    Gdiplus::Pen penBadge(isPortable ? Gdiplus::Color(255, 66, 138, 255) : Gdiplus::Color(255, 0, 196, 158), SF(1.0f));
    FillRoundRect(g, badgeRc.X, badgeRc.Y, badgeRc.Width, badgeRc.Height, SF(10), brBadgeFill);
    DrawRoundRect(g, badgeRc.X, badgeRc.Y, badgeRc.Width, badgeRc.Height, SF(10), penBadge);
    Gdiplus::SolidBrush brBadgeTxt(isPortable ? colAccentCyan : colAccentTeal);
    g.DrawString(modeTag.c_str(), -1, &fBadge, badgeRc, &sfCenter, &brBadgeTxt);

    // Subtitle
    std::wstring subW = Utf8ToWide(g_state.spec.subtitle.empty() ? "由 TTC 生成 · 护肝优选（关闭自动 100% 无损还原）" : g_state.spec.subtitle);
    Gdiplus::RectF subRc(SF(kPadX), SF(45), static_cast<float>(lay.disableAll.left - S(kPadX + 12)), SF(18));
    g.DrawString(subW.c_str(), -1, &fSubtitle, subRc, &sfLeft, &brMuted);

    // Live connection status dot + label
    Gdiplus::SolidBrush brDot(attached ? colAccentTeal : colWarnAmber);
    g.FillEllipse(&brDot, SF(kPadX), SF(74), SF(8), SF(8));
    if (attached) {
        Gdiplus::SolidBrush brGlow(Gdiplus::Color(60, 0, 224, 180));
        g.FillEllipse(&brGlow, SF(kPadX - 3), SF(71), SF(14), SF(14));
    }
    std::wstring connText = attached
        ? (L"已连接 " + Utf8ToWide(g_state.spec.processName) + L" · PID " + std::to_wstring(g_state.pid))
        : (L"等待游戏启动：" + Utf8ToWide(g_state.spec.processName));
    Gdiplus::SolidBrush brConn(attached ? colAccentTeal : colWarnAmber);
    Gdiplus::RectF connRc(SF(kPadX + 16), SF(68), static_cast<float>(lay.keyMode.left - S(kPadX + 26)), SF(20));
    g.DrawString(connText.c_str(), -1, &fSubtitle, connRc, &sfLeft, &brConn);

    // Top-right button: 全部关闭 (Ctrl+F8)
    {
        Gdiplus::RectF rc(static_cast<float>(lay.disableAll.left), static_cast<float>(lay.disableAll.top),
            static_cast<float>(lay.disableAll.right - lay.disableAll.left), static_cast<float>(lay.disableAll.bottom - lay.disableAll.top));
        Gdiplus::SolidBrush brFill(g_state.hoverDisableAll ? Gdiplus::Color(255, 56, 26, 36) : Gdiplus::Color(255, 22, 30, 45));
        Gdiplus::Pen pen(g_state.hoverDisableAll ? colErrRed : Gdiplus::Color(255, 52, 68, 96), SF(1.0f));
        FillRoundRect(g, rc.X, rc.Y, rc.Width, rc.Height, SF(7), brFill);
        DrawRoundRect(g, rc.X, rc.Y, rc.Width, rc.Height, SF(7), pen);
        Gdiplus::SolidBrush brTxt(g_state.hoverDisableAll ? colErrRed : colTextPrimary);
        g.DrawString(L"全部还原 Ctrl+F8", -1, &fBtn, rc, &sfCenter, &brTxt);
    }

    // Toolbar pill toggle: 小键盘 / 主键盘
    {
        Gdiplus::RectF rc(static_cast<float>(lay.keyMode.left), static_cast<float>(lay.keyMode.top),
            static_cast<float>(lay.keyMode.right - lay.keyMode.left), static_cast<float>(lay.keyMode.bottom - lay.keyMode.top));
        Gdiplus::SolidBrush brFill(g_state.hoverKeyMode ? Gdiplus::Color(255, 27, 38, 56) : Gdiplus::Color(255, 19, 26, 39));
        Gdiplus::Pen pen(g_state.useMainKeys ? colAccentCyan : Gdiplus::Color(255, 42, 56, 80), SF(1.0f));
        FillRoundRect(g, rc.X, rc.Y, rc.Width, rc.Height, SF(7), brFill);
        DrawRoundRect(g, rc.X, rc.Y, rc.Width, rc.Height, SF(7), pen);
        std::wstring kmTxt = g_state.useMainKeys ? L"快捷键：主键盘 (*=Shift+8)" : L"快捷键：小键盘 (点此切换)";
        Gdiplus::SolidBrush brTxt(g_state.useMainKeys ? colAccentCyan : colTextMuted);
        g.DrawString(kmTxt.c_str(), -1, &fBadge, rc, &sfCenter, &brTxt);
    }

    // 3. Clipped Card List Viewport
    Gdiplus::GraphicsState saved = g.Save();
    g.SetClip(Gdiplus::Rect(lay.listViewport.left, lay.listViewport.top,
        lay.listViewport.right - lay.listViewport.left,
        lay.listViewport.bottom - lay.listViewport.top));

    for (size_t i = 0; i < g_state.spec.entries.size(); ++i) {
        const auto& e = g_state.spec.entries[i];
        RECT card = GetRowCardRect(i, width);
        if (card.bottom < lay.listViewport.top || card.top > lay.listViewport.bottom)
            continue;

        bool isHover = (static_cast<int>(i) == g_state.hoverRow);
        bool isNum = IsNumericInputEntry(e);
        float cx = static_cast<float>(card.left);
        float cy = static_cast<float>(card.top);
        float cw = static_cast<float>(card.right - card.left);
        float ch = static_cast<float>(card.bottom - card.top);

        // Card background & border
        Gdiplus::SolidBrush brCard(e.active ? colCardActive : (isHover ? colCardHover : colCardIdle));
        Gdiplus::Pen penCard(e.active ? Gdiplus::Color(255, 0, 178, 144) : (isHover ? colBorderHover : colBorder), SF(1.0f));
        FillRoundRect(g, cx, cy, cw, ch, SF(8), brCard);
        DrawRoundRect(g, cx, cy, cw, ch, SF(8), penCard);

        // Active glowing left edge bar
        if (e.active) {
            Gdiplus::SolidBrush brGlowBar(colAccentTeal);
            FillRoundRect(g, cx + SF(1.5f), cy + SF(7), SF(3.5f), ch - SF(14), SF(2), brGlowBar);
        }

        // Hotkey pill badge
        std::string keyStr = g_state.useMainKeys ? e.mainKeyLabel : e.hotkeyLabel;
        Gdiplus::RectF keyRc(cx + SF(12), cy + (ch - SF(22)) * 0.5f, SF(64), SF(22));
        Gdiplus::SolidBrush brKeyBg(e.active ? Gdiplus::Color(255, 13, 56, 56) : Gdiplus::Color(255, 25, 36, 54));
        Gdiplus::Pen penKey(e.active ? Gdiplus::Color(255, 0, 196, 158) : Gdiplus::Color(255, 44, 62, 92), SF(1.0f));
        FillRoundRect(g, keyRc.X, keyRc.Y, keyRc.Width, keyRc.Height, SF(5), brKeyBg);
        DrawRoundRect(g, keyRc.X, keyRc.Y, keyRc.Width, keyRc.Height, SF(5), penKey);
        Gdiplus::SolidBrush brKeyTxt(e.active ? colAccentTeal : colAccentCyan);
        g.DrawString(Utf8ToWide(keyStr).c_str(), -1, &fKey, keyRc, &sfCenter, &brKeyTxt);

        if (isNum) {
            // Numeric input row: [Hotkey] [Name]   [Status] [Dark Edit Box] [应用]
            RECT editRc = GetRowEditBoxRect(card);
            RECT applyRc = GetRowApplyBtnRect(card);

            // Name
            float nameX = keyRc.X + keyRc.Width + SF(12);
            float statusW = SF(124);
            float nameW = std::max(SF(80), static_cast<float>(editRc.left) - nameX - statusW - SF(12));
            Gdiplus::RectF nameRc(nameX, cy, nameW, ch);
            g.DrawString(Utf8ToWide(e.name).c_str(), -1, &fRowTitle, nameRc, &sfLeft, &brWhite);

            // Subtle status text left of edit box
            std::string st = e.statusText.empty() ? "写入型" : e.statusText;
            Gdiplus::SolidBrush brSt(e.hasError ? colErrRed : (e.active ? colAccentTeal : colTextMuted));
            Gdiplus::RectF stRc(nameX + nameW + SF(4), cy, statusW, ch);
            g.DrawString(Utf8ToWide(st).c_str(), -1, &fStatus, stRc, &sfRight, &brSt);

            // Dark themed Edit frame (native EDIT sits cleanly inside)
            Gdiplus::SolidBrush brEdBg(Gdiplus::Color(255, 10, 14, 22));
            Gdiplus::Pen penEd(e.active ? Gdiplus::Color(255, 0, 178, 144) : Gdiplus::Color(255, 45, 62, 90), SF(1.0f));
            FillRoundRect(g, static_cast<float>(editRc.left), static_cast<float>(editRc.top),
                static_cast<float>(editRc.right - editRc.left), static_cast<float>(editRc.bottom - editRc.top), SF(5), brEdBg);
            DrawRoundRect(g, static_cast<float>(editRc.left), static_cast<float>(editRc.top),
                static_cast<float>(editRc.right - editRc.left), static_cast<float>(editRc.bottom - editRc.top), SF(5), penEd);

            if (drawInlineEditTextForPreview) {
                Gdiplus::RectF edTxtRc(static_cast<float>(editRc.left + S(6)), static_cast<float>(editRc.top),
                    static_cast<float>(editRc.right - editRc.left - S(12)), static_cast<float>(editRc.bottom - editRc.top));
                g.DrawString(Utf8ToWide(e.targetValue).c_str(), -1, &fKey, edTxtRc, &sfRight, &brWhite);
            }

            // Sleek Apply button
            bool hoverBtn = isHover && g_state.hoverApplyBtn;
            Gdiplus::RectF abRc(static_cast<float>(applyRc.left), static_cast<float>(applyRc.top),
                static_cast<float>(applyRc.right - applyRc.left), static_cast<float>(applyRc.bottom - applyRc.top));
            Gdiplus::SolidBrush brApply(e.active
                ? (hoverBtn ? Gdiplus::Color(255, 0, 210, 168) : Gdiplus::Color(255, 0, 168, 136))
                : (hoverBtn ? Gdiplus::Color(255, 64, 142, 255) : colAccentBlue));
            FillRoundRect(g, abRc.X, abRc.Y, abRc.Width, abRc.Height, SF(6), brApply);
            g.DrawString(e.active ? L"更新" : L"应用", -1, &fBtn, abRc, &sfCenter, &brWhite);
        } else {
            // Boolean switch row: [Hotkey] [Name]   [Status] [Pill Toggle Switch]
            float swW = SF(40);
            float swH = SF(22);
            float swX = cx + cw - SF(12) - swW;
            float swY = cy + (ch - swH) * 0.5f;

            float nameX = keyRc.X + keyRc.Width + SF(12);
            float statusW = SF(124);
            float nameW = std::max(SF(100), swX - nameX - statusW - SF(14));
            Gdiplus::RectF nameRc(nameX, cy, nameW, ch);
            g.DrawString(Utf8ToWide(e.name).c_str(), -1, &fRowTitle, nameRc, &sfLeft, &brWhite);

            std::string st = e.statusText.empty() ? (e.active ? "已开启" : "未开启") : e.statusText;
            Gdiplus::SolidBrush brSt(e.hasError ? colErrRed : (e.active ? colAccentTeal : colTextMuted));
            Gdiplus::RectF stRc(nameX + nameW + SF(4), cy, statusW, ch);
            g.DrawString(Utf8ToWide(st).c_str(), -1, &fStatus, stRc, &sfRight, &brSt);

            // Anti-aliased pill toggle switch
            Gdiplus::SolidBrush brTrack(e.active ? Gdiplus::Color(255, 0, 188, 152) : Gdiplus::Color(255, 36, 48, 68));
            FillRoundRect(g, swX, swY, swW, swH, swH * 0.5f, brTrack);
            float knobD = swH - SF(4);
            float knobX = e.active ? (swX + swW - knobD - SF(2)) : (swX + SF(2));
            Gdiplus::SolidBrush brKnob(e.active ? Gdiplus::Color(255, 255, 255, 255) : Gdiplus::Color(255, 148, 165, 190));
            g.FillEllipse(&brKnob, knobX, swY + SF(2), knobD, knobD);
        }
    }

    // Custom sleek slim dark scrollbar
    if (g_state.maxScrollY > 0) {
        Gdiplus::SolidBrush brTrack(Gdiplus::Color(110, 24, 34, 52));
        FillRoundRect(g, static_cast<float>(lay.scrollTrack.left + S(2)), static_cast<float>(lay.scrollTrack.top),
            static_cast<float>(lay.scrollTrack.right - lay.scrollTrack.left - S(4)),
            static_cast<float>(lay.scrollTrack.bottom - lay.scrollTrack.top), SF(3), brTrack);

        Gdiplus::SolidBrush brThumb(g_state.draggingThumb ? colAccentCyan : Gdiplus::Color(220, 74, 102, 144));
        FillRoundRect(g, static_cast<float>(lay.scrollThumb.left), static_cast<float>(lay.scrollThumb.top),
            static_cast<float>(lay.scrollThumb.right - lay.scrollThumb.left),
            static_cast<float>(lay.scrollThumb.bottom - lay.scrollThumb.top), SF(3), brThumb);
    }

    g.Restore(saved);

    // 4. Footer status bar
    int ftrTop = lay.listViewport.bottom;
    g.DrawLine(&penDivider, 0, ftrTop, width, ftrTop);
    Gdiplus::SolidBrush brFtr(Gdiplus::Color(255, 13, 18, 28));
    g.FillRectangle(&brFtr, 0, ftrTop + 1, width, height - ftrTop);

    int activeCount = 0;
    for (const auto& e : g_state.spec.entries) if (e.active) ++activeCount;
    std::wstring ftrLeft = L"共 " + std::to_wstring(g_state.spec.entries.size()) + L" 项 · 已启用 " + std::to_wstring(activeCount) + L" 项 · 关闭自动 100% 还原原指令";
    Gdiplus::RectF ftrRc(SF(kPadX), static_cast<float>(ftrTop + 1), static_cast<float>(width - S(kPadX * 2 + 118)), static_cast<float>(height - ftrTop - 1));
    g.DrawString(ftrLeft.c_str(), -1, &fBadge, ftrRc, &sfLeft, &brMuted);

    Gdiplus::SolidBrush brBrand(Gdiplus::Color(255, 178, 136, 255));
    Gdiplus::RectF brandRc(static_cast<float>(width - S(kPadX + 114)), static_cast<float>(ftrTop + 1), SF(114), static_cast<float>(height - ftrTop - 1));
    g.DrawString(L"Powered by TTC", -1, &fBadge, brandRc, &sfRight, &brBrand);
}

void ToggleIndex(size_t idx) {
    if (idx >= g_state.spec.entries.size()) return;
    auto& e = g_state.spec.entries[idx];
    if (IsNumericInputEntry(e)) {
        if (idx < g_itemEdits.size() && g_itemEdits[idx]) {
            wchar_t valBuf[128] = {};
            GetWindowTextW(g_itemEdits[idx], valBuf, 128);
            std::string typed = WideToUtf8(valBuf);
            if (!typed.empty()) e.targetValue = typed;
        }
        EnableEntry(e);
    } else if (e.active) {
        DisableEntry(e);
    } else {
        EnableEntry(e);
    }
    if (g_hwnd) InvalidateRect(g_hwnd, nullptr, FALSE);
}

void PollHotkeys() {
    HWND fg = GetForegroundWindow();
    if (!fg) return;
    DWORD fgPid = 0;
    GetWindowThreadProcessId(fg, &fgPid);
    bool allowedFg = (fgPid == GetCurrentProcessId()) || (g_state.pid != 0 && fgPid == g_state.pid);
    if (!allowedFg) return;

    if (fgPid == GetCurrentProcessId()) {
        HWND focusWnd = GetFocus();
        if (focusWnd) {
            wchar_t cls[32] = {};
            if (GetClassNameW(focusWnd, cls, 32) > 0 && _wcsicmp(cls, L"Edit") == 0)
                return;
        }
    }

    bool ctrlDown = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
    bool f8Down = (GetAsyncKeyState(VK_F8) & 0x8000) != 0;
    bool disableAllNow = ctrlDown && f8Down;
    if (disableAllNow && !g_state.prevDisableAllDown) {
        RestoreAll();
        if (g_hwnd) InvalidateRect(g_hwnd, nullptr, FALSE);
    }
    g_state.prevDisableAllDown = disableAllNow;

    bool shiftDown = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
    size_t count = std::min<size_t>(g_state.spec.entries.size(), 64);
    for (size_t i = 0; i < count; ++i) {
        const auto& e = g_state.spec.entries[i];
        int vk = g_state.useMainKeys ? e.mainKeyVk : e.hotkeyVk;
        if (vk <= 0) continue;
        bool needShift = g_state.useMainKeys && e.mainKeyShift;
        bool down = ((GetAsyncKeyState(vk) & 0x8000) != 0) && (!needShift || shiftDown);
        if (down && !g_state.prevKeyDown[i] && !ctrlDown) {
            ToggleIndex(i);
        }
        g_state.prevKeyDown[i] = down;
    }
}

WNDPROC g_origEditProc = nullptr;

LRESULT CALLBACK EditEnterProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    if (msg == WM_KEYDOWN && wp == VK_RETURN) {
        int ctlId = GetDlgCtrlID(hwnd);
        if (ctlId >= kCtrlEditBase) {
            ToggleIndex(static_cast<size_t>(ctlId - kCtrlEditBase));
            SetFocus(g_hwnd);
            return 0;
        }
    }
    if (msg == WM_CHAR && wp == VK_RETURN) {
        return 0; // suppress beep
    }
    return CallWindowProcW(g_origEditProc, hwnd, msg, wp, lp);
}

void RecreateEditFont() {
    if (g_fontEdit) DeleteObject(g_fontEdit);
    g_fontEdit = CreateFontW(-S(13), 0, 0, 0, FW_SEMIBOLD, FALSE, FALSE, FALSE, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Consolas");
    for (HWND ed : g_itemEdits) {
        if (ed) SendMessageW(ed, WM_SETFONT, reinterpret_cast<WPARAM>(g_fontEdit), TRUE);
    }
}

void UpdateHover(HWND hwnd, int mx, int my) {
    RECT cli = {};
    GetClientRect(hwnd, &cli);
    UiHitRects lay = ComputeLayoutRects(cli.right, cli.bottom);
    POINT pt = { mx, my };

    bool newDis = PtInRect(&lay.disableAll, pt) != 0;
    bool newKm = PtInRect(&lay.keyMode, pt) != 0;
    int newRow = -1;
    bool newApply = false;
    if (PtInRect(&lay.listViewport, pt)) {
        for (size_t i = 0; i < g_state.spec.entries.size(); ++i) {
            RECT card = GetRowCardRect(i, cli.right);
            if (PtInRect(&card, pt)) {
                newRow = static_cast<int>(i);
                if (IsNumericInputEntry(g_state.spec.entries[i])) {
                    RECT ab = GetRowApplyBtnRect(card);
                    newApply = PtInRect(&ab, pt) != 0;
                }
                break;
            }
        }
    }

    if (newDis != g_state.hoverDisableAll || newKm != g_state.hoverKeyMode || newRow != g_state.hoverRow || newApply != g_state.hoverApplyBtn) {
        g_state.hoverDisableAll = newDis;
        g_state.hoverKeyMode = newKm;
        g_state.hoverRow = newRow;
        g_state.hoverApplyBtn = newApply;
        InvalidateRect(hwnd, nullptr, FALSE);
    }
}

LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    switch (msg) {
        case WM_ERASEBKGND:
            return 1; // Double-buffered WM_PAINT draws entire frame cleanly
        case WM_PAINT: {
            PAINTSTRUCT ps = {};
            HDC hdc = BeginPaint(hwnd, &ps);
            RECT cli = {};
            GetClientRect(hwnd, &cli);
            int w = std::max(1, static_cast<int>(cli.right - cli.left));
            int h = std::max(1, static_cast<int>(cli.bottom - cli.top));

            HDC memDc = CreateCompatibleDC(hdc);
            HBITMAP bmp = CreateCompatibleBitmap(hdc, w, h);
            HGDIOBJ oldBmp = SelectObject(memDc, bmp);
            {
                Gdiplus::Graphics g(memDc);
                RenderUiFrame(g, w, h, false);
            }
            BitBlt(hdc, 0, 0, w, h, memDc, 0, 0, SRCCOPY);
            SelectObject(memDc, oldBmp);
            DeleteObject(bmp);
            DeleteDC(memDc);
            EndPaint(hwnd, &ps);
            return 0;
        }
        case WM_CTLCOLOREDIT: {
            HDC hdc = reinterpret_cast<HDC>(wp);
            SetTextColor(hdc, RGB(238, 244, 252));
            SetBkColor(hdc, RGB(10, 14, 22));
            return reinterpret_cast<LRESULT>(g_brEditBg);
        }
        case WM_SETCURSOR: {
            if (LOWORD(lp) == HTCLIENT) {
                bool hand = g_state.hoverDisableAll || g_state.hoverKeyMode || g_state.hoverApplyBtn
                    || (g_state.hoverRow >= 0 && !IsNumericInputEntry(g_state.spec.entries[static_cast<size_t>(g_state.hoverRow)]));
                SetCursor(LoadCursorW(nullptr, hand ? IDC_HAND : IDC_ARROW));
                return TRUE;
            }
            break;
        }
        case WM_MOUSEMOVE: {
            int mx = static_cast<int>(static_cast<int16_t>(LOWORD(lp)));
            int my = static_cast<int>(static_cast<int16_t>(HIWORD(lp)));
            if (g_state.draggingThumb && g_state.maxScrollY > 0) {
                RECT cli = {};
                GetClientRect(hwnd, &cli);
                UiHitRects lay = ComputeLayoutRects(cli.right, cli.bottom);
                int trackH = (lay.scrollTrack.bottom - lay.scrollTrack.top) - (lay.scrollThumb.bottom - lay.scrollThumb.top);
                if (trackH > 0) {
                    int dy = my - g_state.dragStartMouseY;
                    g_state.scrollY = std::clamp(g_state.dragStartScrollY + MulDiv(dy, g_state.maxScrollY, trackH), 0, g_state.maxScrollY);
                    SyncEditControlPositions(hwnd);
                    InvalidateRect(hwnd, nullptr, FALSE);
                }
                return 0;
            }
            TRACKMOUSEEVENT tme = { sizeof(tme), TME_LEAVE, hwnd, 0 };
            TrackMouseEvent(&tme);
            UpdateHover(hwnd, mx, my);
            return 0;
        }
        case WM_MOUSELEAVE: {
            if (g_state.hoverRow != -1 || g_state.hoverDisableAll || g_state.hoverKeyMode || g_state.hoverApplyBtn) {
                g_state.hoverRow = -1;
                g_state.hoverDisableAll = false;
                g_state.hoverKeyMode = false;
                g_state.hoverApplyBtn = false;
                InvalidateRect(hwnd, nullptr, FALSE);
            }
            return 0;
        }
        case WM_LBUTTONDOWN: {
            SetFocus(hwnd);
            int mx = static_cast<int>(static_cast<int16_t>(LOWORD(lp)));
            int my = static_cast<int>(static_cast<int16_t>(HIWORD(lp)));
            RECT cli = {};
            GetClientRect(hwnd, &cli);
            UiHitRects lay = ComputeLayoutRects(cli.right, cli.bottom);
            POINT pt = { mx, my };

            if (g_state.maxScrollY > 0 && PtInRect(&lay.scrollThumb, pt)) {
                g_state.draggingThumb = true;
                g_state.dragStartMouseY = my;
                g_state.dragStartScrollY = g_state.scrollY;
                SetCapture(hwnd);
                return 0;
            }
            if (PtInRect(&lay.disableAll, pt)) {
                RestoreAll();
                InvalidateRect(hwnd, nullptr, FALSE);
                return 0;
            }
            if (PtInRect(&lay.keyMode, pt)) {
                g_state.useMainKeys = !g_state.useMainKeys;
                InvalidateRect(hwnd, nullptr, FALSE);
                return 0;
            }
            if (PtInRect(&lay.listViewport, pt)) {
                for (size_t i = 0; i < g_state.spec.entries.size(); ++i) {
                    RECT card = GetRowCardRect(i, cli.right);
                    if (PtInRect(&card, pt)) {
                        if (IsNumericInputEntry(g_state.spec.entries[i])) {
                            RECT ab = GetRowApplyBtnRect(card);
                            if (PtInRect(&ab, pt)) {
                                ToggleIndex(i);
                            } else if (i < g_itemEdits.size() && g_itemEdits[i]) {
                                SetFocus(g_itemEdits[i]);
                            }
                        } else {
                            ToggleIndex(i);
                        }
                        return 0;
                    }
                }
            }
            return 0;
        }
        case WM_LBUTTONUP: {
            if (g_state.draggingThumb) {
                g_state.draggingThumb = false;
                ReleaseCapture();
                InvalidateRect(hwnd, nullptr, FALSE);
            }
            return 0;
        }
        case WM_MOUSEWHEEL: {
            if (g_state.maxScrollY > 0) {
                int delta = GET_WHEEL_DELTA_WPARAM(wp);
                int step = S(kRowStride) * 2;
                int next = std::clamp(g_state.scrollY + (delta > 0 ? -step : step), 0, g_state.maxScrollY);
                if (next != g_state.scrollY) {
                    g_state.scrollY = next;
                    SyncEditControlPositions(hwnd);
                    InvalidateRect(hwnd, nullptr, FALSE);
                }
            }
            return 0;
        }
        case WM_SIZE: {
            SyncEditControlPositions(hwnd);
            InvalidateRect(hwnd, nullptr, FALSE);
            return 0;
        }
        case WM_DPICHANGED: {
            g_dpi = HIWORD(wp);
            const RECT* suggested = reinterpret_cast<const RECT*>(lp);
            if (suggested) {
                SetWindowPos(hwnd, nullptr, suggested->left, suggested->top,
                    suggested->right - suggested->left, suggested->bottom - suggested->top,
                    SWP_NOZORDER | SWP_NOACTIVATE);
            }
            RecreateEditFont();
            SyncEditControlPositions(hwnd);
            InvalidateRect(hwnd, nullptr, FALSE);
            return 0;
        }
        case WM_TIMER: {
            if (wp == kTimerTick) {
                DWORD prevPid = g_state.pid;
                AttachOrMaintainProcess();
                PulseLocks();
                PollHotkeys();
                if (prevPid != g_state.pid) {
                    InvalidateRect(hwnd, nullptr, FALSE);
                }
            }
            return 0;
        }
        case WM_CLOSE:
            RestoreAll();
            DestroyWindow(hwnd);
            return 0;
        case WM_DESTROY:
            KillTimer(hwnd, kTimerTick);
            RestoreAll();
            if (g_state.hProc) { CloseHandle(g_state.hProc); g_state.hProc = nullptr; }
            PostQuitMessage(0);
            return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

// ---------------- Headless Self-Test & Preview PNG Modes ----------------

int RunSelfTest(DWORD targetPid, const wchar_t* readyHoldFile, const wchar_t* releaseHoldFile) {
    HANDLE h = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE | PROCESS_QUERY_INFORMATION, FALSE, targetPid);
    if (!h) {
        std::fprintf(stderr, "SELFTEST_FAIL: OpenProcess(%lu) failed (%lu)\n", targetPid, GetLastError());
        return 2;
    }
    g_state.pid = targetPid;
    g_state.hProc = h;
    RefreshModules(targetPid, g_state.modules);

    int enabled = 0;
    for (auto& e : g_state.spec.entries) {
        if (EnableEntry(e)) {
            ++enabled;
        } else {
            std::fprintf(stderr, "SELFTEST_ENTRY_FAIL id=%s kind=%s status=%s\n", e.id.c_str(), e.kind.c_str(), e.statusText.c_str());
        }
    }
    PulseLocks();

    if (readyHoldFile && releaseHoldFile) {
        HANDLE hf = CreateFileW(readyHoldFile, GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (hf != INVALID_HANDLE_VALUE) {
            const char* ok = "HOLDING\n";
            DWORD wr = 0;
            WriteFile(hf, ok, 8, &wr, nullptr);
            CloseHandle(hf);
        }
        ULONGLONG deadline = GetTickCount64() + 8000;
        while (GetTickCount64() < deadline) {
            if (GetFileAttributesW(releaseHoldFile) != INVALID_FILE_ATTRIBUTES) break;
            Sleep(15);
        }
    }

    int restored = 0;
    for (auto& e : g_state.spec.entries) {
        if (e.active) {
            DisableEntry(e);
            ++restored;
        }
    }
    RestoreAllDeployedNamedCaves();
    StopSchemeBProbe();
    CloseHandle(h);
    g_state.hProc = nullptr;
    std::printf("SELFTEST_OK entries=%zu enabled=%d restored=%d\n", g_state.spec.entries.size(), enabled, restored);
    return (enabled == static_cast<int>(g_state.spec.entries.size()) && restored == enabled) ? 0 : 3;
}

bool GetPngEncoderClsid(CLSID& outClsid) {
    UINT num = 0, size = 0;
    Gdiplus::GetImageEncodersSize(&num, &size);
    if (size == 0) return false;
    std::vector<uint8_t> buf(size);
    auto* encoders = reinterpret_cast<Gdiplus::ImageCodecInfo*>(buf.data());
    Gdiplus::GetImageEncoders(num, size, encoders);
    for (UINT i = 0; i < num; ++i) {
        if (encoders[i].MimeType && wcscmp(encoders[i].MimeType, L"image/png") == 0) {
            outClsid = encoders[i].Clsid;
            return true;
        }
    }
    return false;
}

int RunRenderPreview(const wchar_t* pngPath, UINT previewDpi) {
    g_dpi = previewDpi;
    // Mark first switch & first numeric item active for realistic visual preview
    bool markedSw = false, markedNum = false;
    for (auto& e : g_state.spec.entries) {
        if (!markedSw && !IsNumericInputEntry(e)) { e.active = true; e.statusText = "已开启"; markedSw = true; }
        else if (!markedNum && IsNumericInputEntry(e)) { e.active = true; e.statusText = "已设 " + e.targetValue; markedNum = true; }
    }
    int rows = static_cast<int>(g_state.spec.entries.size());
    int logicalH = std::min(740, std::max(300, kHeaderLogicalH + kFooterLogicalH + 20 + rows * kRowStride));
    int w = S(kWinLogicalW);
    int h = S(logicalH);

    Gdiplus::Bitmap bmp(w, h, PixelFormat32bppARGB);
    {
        Gdiplus::Graphics g(&bmp);
        RenderUiFrame(g, w, h, true);
    }
    CLSID clsid = {};
    if (!GetPngEncoderClsid(clsid)) return 4;
    return bmp.Save(pngPath, &clsid, nullptr) == Gdiplus::Ok ? 0 : 5;
}

void EnablePerMonitorV2Dpi() {
    HMODULE hUser = GetModuleHandleW(L"user32.dll");
    if (!hUser) return;
    using SetDpiCtxFn = BOOL(WINAPI*)(DPI_AWARENESS_CONTEXT);
    auto fn = reinterpret_cast<SetDpiCtxFn>(GetProcAddress(hUser, "SetProcessDpiAwarenessContext"));
    if (fn) {
        fn(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    } else {
        SetProcessDPIAware();
    }
}

UINT QueryWindowDpi(HWND hwnd) {
    HMODULE hUser = GetModuleHandleW(L"user32.dll");
    if (hUser) {
        using GetDpiForWindowFn = UINT(WINAPI*)(HWND);
        auto fn = reinterpret_cast<GetDpiForWindowFn>(GetProcAddress(hUser, "GetDpiForWindow"));
        if (fn && hwnd) {
            UINT d = fn(hwnd);
            if (d >= 72 && d <= 480) return d;
        }
    }
    HDC hdc = GetDC(nullptr);
    UINT dpi = hdc ? static_cast<UINT>(GetDeviceCaps(hdc, LOGPIXELSX)) : 96;
    if (hdc) ReleaseDC(nullptr, hdc);
    return dpi >= 72 ? dpi : 96;
}

} // namespace

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE, LPWSTR, int nCmdShow) {
    EnablePerMonitorV2Dpi();

    Gdiplus::GdiplusStartupInput gdipIn;
    ULONG_PTR gdipToken = 0;
    Gdiplus::GdiplusStartup(&gdipToken, &gdipIn, nullptr);

    std::string loadErr;
    if (!LoadSpecFromSelfOrSibling(g_state.spec, loadErr)) {
        std::wstring msg = L"未检测到嵌入的修改器配置。\n" + Utf8ToWide(loadErr);
        MessageBoxW(nullptr, msg.c_str(), L"Cheat L 独立修改器", MB_ICONWARNING | MB_OK);
        Gdiplus::GdiplusShutdown(gdipToken);
        return 1;
    }

    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (argv) {
        if (argc >= 3 && wcscmp(argv[1], L"--self-test") == 0) {
            DWORD pid = static_cast<DWORD>(_wtoi(argv[2]));
            const wchar_t* holdReady = (argc >= 6 && wcscmp(argv[3], L"--hold") == 0) ? argv[4] : nullptr;
            const wchar_t* holdRel = (argc >= 6 && wcscmp(argv[3], L"--hold") == 0) ? argv[5] : nullptr;
            int rc = RunSelfTest(pid, holdReady, holdRel);
            LocalFree(argv);
            Gdiplus::GdiplusShutdown(gdipToken);
            return rc;
        }
        if (argc >= 3 && wcscmp(argv[1], L"--render-preview") == 0) {
            UINT previewDpi = (argc >= 4) ? static_cast<UINT>(_wtoi(argv[3])) : QueryWindowDpi(nullptr);
            if (previewDpi < 96 || previewDpi > 384) previewDpi = 120;
            int rc = RunRenderPreview(argv[2], previewDpi);
            LocalFree(argv);
            Gdiplus::GdiplusShutdown(gdipToken);
            return rc;
        }
        LocalFree(argv);
    }

    g_dpi = QueryWindowDpi(nullptr);
    g_brEditBg = CreateSolidBrush(RGB(10, 14, 22));

    WNDCLASSEXW wc = {};
    wc.cbSize = sizeof(wc);
    wc.style = CS_HREDRAW | CS_VREDRAW;
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.hIcon = static_cast<HICON>(LoadImageW(hInst, MAKEINTRESOURCEW(101), IMAGE_ICON, GetSystemMetrics(SM_CXICON), GetSystemMetrics(SM_CYICON), LR_DEFAULTCOLOR));
    wc.hIconSm = static_cast<HICON>(LoadImageW(hInst, MAKEINTRESOURCEW(101), IMAGE_ICON, GetSystemMetrics(SM_CXSMICON), GetSystemMetrics(SM_CYSMICON), LR_DEFAULTCOLOR));
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.hbrBackground = nullptr;
    wc.lpszClassName = L"CheatLMiniTrainerWndV2";
    RegisterClassExW(&wc);

    int rows = static_cast<int>(g_state.spec.entries.size());
    int logicalClientH = std::min(740, std::max(300, kHeaderLogicalH + kFooterLogicalH + 20 + rows * kRowStride));
    DWORD winStyle = WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX | WS_CLIPCHILDREN;
    RECT winRc = { 0, 0, S(kWinLogicalW), S(logicalClientH) };
    AdjustWindowRectEx(&winRc, winStyle, FALSE, 0);

    std::wstring title = Utf8ToWide(g_state.spec.gameTitle) + L" · TTC 独立修改器";
    g_hwnd = CreateWindowExW(
        0, wc.lpszClassName, title.c_str(), winStyle,
        CW_USEDEFAULT, CW_USEDEFAULT,
        winRc.right - winRc.left, winRc.bottom - winRc.top,
        nullptr, nullptr, hInst, nullptr);

    // Enable Windows 10/11 immersive dark title bar
    BOOL useDark = TRUE;
    DwmSetWindowAttribute(g_hwnd, 20, &useDark, sizeof(useDark));
    DwmSetWindowAttribute(g_hwnd, 19, &useDark, sizeof(useDark));

    g_dpi = QueryWindowDpi(g_hwnd);
    RecreateEditFont();

    // Create dark borderless EDIT child controls ONLY for numeric input rows
    g_itemEdits.assign(g_state.spec.entries.size(), nullptr);
    for (size_t i = 0; i < g_state.spec.entries.size(); ++i) {
        const auto& e = g_state.spec.entries[i];
        if (IsNumericInputEntry(e)) {
            HWND ed = CreateWindowExW(0, L"EDIT", Utf8ToWide(e.targetValue).c_str(),
                WS_CHILD | WS_VISIBLE | ES_AUTOHSCROLL | ES_RIGHT,
                0, 0, 80, 20, g_hwnd, reinterpret_cast<HMENU>(static_cast<INT_PTR>(kCtrlEditBase + i)), hInst, nullptr);
            SendMessageW(ed, WM_SETFONT, reinterpret_cast<WPARAM>(g_fontEdit), TRUE);
            WNDPROC prev = reinterpret_cast<WNDPROC>(SetWindowLongPtrW(ed, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(EditEnterProc)));
            if (!g_origEditProc) g_origEditProc = prev;
            g_itemEdits[i] = ed;
        }
    }
    SyncEditControlPositions(g_hwnd);

    AttachOrMaintainProcess();
    SetTimer(g_hwnd, kTimerTick, 35, nullptr);

    ShowWindow(g_hwnd, nCmdShow);
    UpdateWindow(g_hwnd);

    MSG m = {};
    while (GetMessageW(&m, nullptr, 0, 0) > 0) {
        TranslateMessage(&m);
        DispatchMessageW(&m);
    }

    if (g_fontEdit) DeleteObject(g_fontEdit);
    if (g_brEditBg) DeleteObject(g_brEditBg);
    Gdiplus::GdiplusShutdown(gdipToken);
    return 0;
}
