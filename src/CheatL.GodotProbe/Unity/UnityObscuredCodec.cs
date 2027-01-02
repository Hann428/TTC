// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Globalization;
using CheatL.Core;

namespace CheatL.GodotProbe.Unity;

/// <summary>
/// Cross-game generic, dynamic-offset codec for XOR-obscured Unity value structs
/// (e.g. CodeStage Anti-Cheat Toolkit <c>ObscuredInt</c>, <c>ObscuredUInt</c>,
/// <c>ObscuredLong</c>, <c>ObscuredULong</c>, <c>ObscuredFloat</c>, <c>ObscuredDouble</c>).
///
/// All field offsets (<c>currentCryptoKey</c>, <c>hiddenValue</c>, <c>fakeValue</c>,
/// <c>fakeValueActive</c>, <c>inited</c>) are resolved dynamically from live Mono/IL2CPP
/// class metadata with zero hardcoded struct layouts.
/// </summary>
internal static class UnityObscuredCodec
{
    internal enum ObscuredKind
    {
        Int32,
        UInt32,
        Int64,
        UInt64,
        Float32,
        Float64,
        Bool,
        Int16,
        Byte
    }

    internal sealed record ObscuredBinding(
        ObscuredKind Kind,
        ulong CryptoKeyAddress,
        ulong HiddenValueAddress,
        ulong FakeValueAddress,
        ulong FakeValueActiveAddress,
        ulong InitedAddress,
        bool IsActkBoolLayout = false,
        bool HasIntegrityHash = false);

    internal enum ObscuredFieldRole
    {
        None,
        CryptoKey,
        HiddenValue,
        FakeValue,
        FakeValueActive,
        Inited,
        IntegrityHash
    }

    internal static ObscuredKind? TryClassifyStructName(string? structName) => structName switch
    {
        "ObscuredInt" or "SafeInt" or "ProtectedInt" or "XorInt" or "CryptoInt" or "EncryptedInt" or "SecuredInt" => ObscuredKind.Int32,
        "ObscuredUInt" or "SafeUInt" or "ProtectedUInt" or "XorUInt" or "CryptoUInt" or "EncryptedUInt" or "SecuredUInt" => ObscuredKind.UInt32,
        "ObscuredLong" or "SafeLong" or "ProtectedLong" or "XorLong" or "CryptoLong" or "EncryptedLong" or "SecuredLong" => ObscuredKind.Int64,
        "ObscuredULong" or "SafeULong" or "ProtectedULong" or "XorULong" or "CryptoULong" or "EncryptedULong" or "SecuredULong" => ObscuredKind.UInt64,
        "ObscuredFloat" or "SafeFloat" or "ProtectedFloat" or "XorFloat" or "CryptoFloat" or "EncryptedFloat" or "SecuredFloat" => ObscuredKind.Float32,
        "ObscuredDouble" or "SafeDouble" or "ProtectedDouble" or "XorDouble" or "CryptoDouble" or "EncryptedDouble" or "SecuredDouble" => ObscuredKind.Float64,
        "ObscuredBool" or "SafeBool" or "ProtectedBool" or "XorBool" or "CryptoBool" or "EncryptedBool" or "SecuredBool" => ObscuredKind.Bool,
        "ObscuredShort" or "SafeShort" or "ProtectedShort" or "XorShort" or "CryptoShort" or "EncryptedShort" or "SecuredShort" => ObscuredKind.Int16,
        "ObscuredByte" or "SafeByte" or "ProtectedByte" or "XorByte" or "CryptoByte" or "EncryptedByte" or "SecuredByte" => ObscuredKind.Byte,
        _ => null
    };

    /// <summary>
    /// Name-agnostic structural fallback for custom XOR-obscured Unity value structs (e.g., <c>MaskedInt</c>,
    /// <c>SecureNum</c>, <c>AntiCheatFloat</c>): requires explicit crypto/xor key AND hidden/encrypted value field names
    /// so ordinary gameplay structs are never misclassified.
    /// </summary>
    internal static ObscuredKind? TryInferStructuralObscuredKind(
        string? structName,
        string? keyFieldName,
        byte keyMonoType,
        string? hiddenFieldName,
        byte hiddenMonoType,
        byte fakeMonoType,
        out bool isActkBool)
    {
        isActkBool = false;
        if (string.IsNullOrWhiteSpace(keyFieldName) || string.IsNullOrWhiteSpace(hiddenFieldName))
            return null;
        string kl = keyFieldName.Trim().TrimStart('_').ToLowerInvariant();
        if (kl.StartsWith("m_", StringComparison.Ordinal)) kl = kl[2..];
        string hl = hiddenFieldName.Trim().TrimStart('_').ToLowerInvariant();
        if (hl.StartsWith("m_", StringComparison.Ordinal)) hl = hl[2..];
        bool strongKey = kl is "currentcryptokey" or "cryptokey" or "xorkey" or "encryptkey" or "obfuscationkey" or "maskkey";
        bool strongHidden = hl is "hiddenvalue" or "encryptedvalue" or "obscuredvalue" or "maskedvalue" or "hidden";
        if (!strongKey || !strongHidden)
            return null;

        // MonoType constants: Boolean=0x02, I1=0x04, U1=0x05, I2=0x06, U2=0x07, I4=0x08, U4=0x09, I8=0x0A, U8=0x0B, R4=0x0C, R8=0x0D, ValueType=0x11
        if (keyMonoType is (0x04 or 0x05))
        {
            if (hiddenMonoType == 0x08 && (fakeMonoType == 0x02 || (structName?.Contains("Bool", StringComparison.OrdinalIgnoreCase) ?? false)))
            {
                isActkBool = true;
                return ObscuredKind.Bool;
            }
            if (hiddenMonoType is (0x02 or 0x04 or 0x05) && (fakeMonoType == 0x02 || (structName?.Contains("Bool", StringComparison.OrdinalIgnoreCase) ?? false)))
                return ObscuredKind.Bool;
            if (hiddenMonoType == 0x05)
                return ObscuredKind.Byte;
        }
        if (keyMonoType == 0x06 && hiddenMonoType == 0x06)
            return ObscuredKind.Int16;
        if (keyMonoType == 0x08)
        {
            if (fakeMonoType == 0x0C || (structName?.Contains("Float", StringComparison.OrdinalIgnoreCase) ?? false))
                return ObscuredKind.Float32;
            if (hiddenMonoType is (0x08 or 0x11))
                return ObscuredKind.Int32;
        }
        if (keyMonoType == 0x09 && hiddenMonoType is (0x09 or 0x08))
            return ObscuredKind.UInt32;
        if (keyMonoType == 0x0A)
        {
            if (fakeMonoType == 0x0D || (structName?.Contains("Double", StringComparison.OrdinalIgnoreCase) ?? false))
                return ObscuredKind.Float64;
            if (hiddenMonoType is (0x0A or 0x11))
                return ObscuredKind.Int64;
        }
        if (keyMonoType == 0x0B && hiddenMonoType is (0x0B or 0x0A))
            return ObscuredKind.UInt64;
        return null;
    }

    internal static ObscuredFieldRole ClassifyObscuredField(string? fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName)) return ObscuredFieldRole.None;
        string s = fieldName.Trim();
        if (s.StartsWith("m_", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        string low = s.TrimStart('_').ToLowerInvariant();
        return low switch
        {
            "currentcryptokey" or "cryptokey" or "xorkey" or "key" or "mask" or "salt" => ObscuredFieldRole.CryptoKey,
            "hiddenvalue" or "encryptedvalue" or "hidden" or "value" or "rawvalue" or "data" => ObscuredFieldRole.HiddenValue,
            "fakevalue" or "plainvalue" or "cachedvalue" => ObscuredFieldRole.FakeValue,
            "fakevalueactive" => ObscuredFieldRole.FakeValueActive,
            "inited" or "initialized" or "isinitialized" => ObscuredFieldRole.Inited,
            "hash" or "hashvalid" or "integrityhash" or "cheatingdetectioninfo" => ObscuredFieldRole.IntegrityHash,
            _ => ObscuredFieldRole.None
        };
    }

    internal static (string TargetType, double Min, double Max, bool IntegerOnly) ScalarDescriptor(ObscuredKind kind) => kind switch
    {
        ObscuredKind.Int32 => ("Int32", int.MinValue, int.MaxValue, true),
        ObscuredKind.UInt32 => ("UInt32", 0d, uint.MaxValue, true),
        ObscuredKind.Int64 => ("Int64", -9_000_000_000_000d, 9_000_000_000_000d, true),
        ObscuredKind.UInt64 => ("UInt64", 0d, 9_000_000_000_000d, true),
        ObscuredKind.Float32 => ("Float32", -1e12d, 1e12d, false),
        ObscuredKind.Float64 => ("Float64", -1e12d, 1e12d, false),
        ObscuredKind.Bool => ("Bool", 0d, 1d, true),
        ObscuredKind.Int16 => ("Int16", short.MinValue, short.MaxValue, true),
        ObscuredKind.Byte => ("Byte", 0d, byte.MaxValue, true),
        _ => ("Int32", int.MinValue, int.MaxValue, true)
    };

    internal static int ValueByteWidth(ObscuredKind kind) => kind switch
    {
        ObscuredKind.Int32 or ObscuredKind.UInt32 or ObscuredKind.Float32 => 4,
        ObscuredKind.Int64 or ObscuredKind.UInt64 or ObscuredKind.Float64 => 8,
        ObscuredKind.Int16 => 2,
        ObscuredKind.Bool or ObscuredKind.Byte => 1,
        _ => 4
    };

    internal static int KeyByteWidth(ObscuredBinding binding) => ValueByteWidth(binding.Kind);

    internal static int HiddenByteWidth(ObscuredBinding binding) =>
        binding.Kind == ObscuredKind.Bool && binding.IsActkBoolLayout ? 4 : ValueByteWidth(binding.Kind);

    internal static bool TryDecode(
        BoundedReader reader,
        ObscuredBinding binding,
        out string formattedValue,
        out byte[] rawHiddenBytes,
        out byte[] rawKeyBytes)
    {
        formattedValue = "";
        rawHiddenBytes = [];
        rawKeyBytes = [];

        int keyWidth = KeyByteWidth(binding);
        int hiddenWidth = HiddenByteWidth(binding);
        if (binding.InitedAddress != 0)
        {
            byte[]? initedRaw = reader.Raw(binding.InitedAddress, 1);
            if (initedRaw == null || initedRaw[0] == 0)
                return false;
        }

        byte[]? keyBytes = reader.Raw(binding.CryptoKeyAddress, keyWidth);
        byte[]? hiddenBytes = reader.Raw(binding.HiddenValueAddress, hiddenWidth);
        if (keyBytes == null || hiddenBytes == null)
            return false;

        rawKeyBytes = keyBytes;
        rawHiddenBytes = hiddenBytes;

        bool fakeActive = false;
        if (binding.FakeValueActiveAddress != 0)
        {
            byte[]? fa = reader.Raw(binding.FakeValueActiveAddress, 1);
            if (fa != null && fa[0] != 0) fakeActive = true;
        }

        switch (binding.Kind)
        {
            case ObscuredKind.Int32:
            {
                int key = BinaryPrimitives.ReadInt32LittleEndian(keyBytes);
                int hidden = BinaryPrimitives.ReadInt32LittleEndian(hiddenBytes);
                int decoded = hidden ^ key;
                if (fakeActive && binding.FakeValueAddress != 0)
                {
                    byte[]? fakeRaw = reader.Raw(binding.FakeValueAddress, 4);
                    if (fakeRaw == null || BinaryPrimitives.ReadInt32LittleEndian(fakeRaw) != decoded)
                        return false;
                }
                formattedValue = decoded.ToString(CultureInfo.InvariantCulture);
                return true;
            }
            case ObscuredKind.UInt32:
            {
                uint key = BinaryPrimitives.ReadUInt32LittleEndian(keyBytes);
                uint hidden = BinaryPrimitives.ReadUInt32LittleEndian(hiddenBytes);
                uint decoded = hidden ^ key;
                if (fakeActive && binding.FakeValueAddress != 0)
                {
                    byte[]? fakeRaw = reader.Raw(binding.FakeValueAddress, 4);
                    if (fakeRaw == null || BinaryPrimitives.ReadUInt32LittleEndian(fakeRaw) != decoded)
                        return false;
                }
                formattedValue = decoded.ToString(CultureInfo.InvariantCulture);
                return true;
            }
            case ObscuredKind.Int64:
            {
                long key = BinaryPrimitives.ReadInt64LittleEndian(keyBytes);
                long hidden = BinaryPrimitives.ReadInt64LittleEndian(hiddenBytes);
                long decoded = hidden ^ key;
                if (fakeActive && binding.FakeValueAddress != 0)
                {
                    byte[]? fakeRaw = reader.Raw(binding.FakeValueAddress, 8);
                    if (fakeRaw == null || BinaryPrimitives.ReadInt64LittleEndian(fakeRaw) != decoded)
                        return false;
                }
                formattedValue = decoded.ToString(CultureInfo.InvariantCulture);
                return true;
            }
            case ObscuredKind.UInt64:
            {
                ulong key = BinaryPrimitives.ReadUInt64LittleEndian(keyBytes);
                ulong hidden = BinaryPrimitives.ReadUInt64LittleEndian(hiddenBytes);
                ulong decoded = hidden ^ key;
                if (fakeActive && binding.FakeValueAddress != 0)
                {
                    byte[]? fakeRaw = reader.Raw(binding.FakeValueAddress, 8);
                    if (fakeRaw == null || BinaryPrimitives.ReadUInt64LittleEndian(fakeRaw) != decoded)
                        return false;
                }
                formattedValue = decoded.ToString(CultureInfo.InvariantCulture);
                return true;
            }
            case ObscuredKind.Float32:
            {
                int key = BinaryPrimitives.ReadInt32LittleEndian(keyBytes);
                int hidden = BinaryPrimitives.ReadInt32LittleEndian(hiddenBytes);
                float decoded = BitConverter.Int32BitsToSingle(hidden ^ key);
                if (!float.IsFinite(decoded)) return false;
                if (fakeActive && binding.FakeValueAddress != 0)
                {
                    byte[]? fakeRaw = reader.Raw(binding.FakeValueAddress, 4);
                    if (fakeRaw == null) return false;
                    float fakeVal = BinaryPrimitives.ReadSingleLittleEndian(fakeRaw);
                    if (!float.IsFinite(fakeVal) || MathF.Abs(fakeVal - decoded) > 1e-3f)
                        return false;
                }
                formattedValue = decoded.ToString("G7", CultureInfo.InvariantCulture);
                return true;
            }
            case ObscuredKind.Float64:
            {
                long key = BinaryPrimitives.ReadInt64LittleEndian(keyBytes);
                long hidden = BinaryPrimitives.ReadInt64LittleEndian(hiddenBytes);
                double decoded = BitConverter.Int64BitsToDouble(hidden ^ key);
                if (!double.IsFinite(decoded)) return false;
                if (fakeActive && binding.FakeValueAddress != 0)
                {
                    byte[]? fakeRaw = reader.Raw(binding.FakeValueAddress, 8);
                    if (fakeRaw == null) return false;
                    double fakeVal = BinaryPrimitives.ReadDoubleLittleEndian(fakeRaw);
                    if (!double.IsFinite(fakeVal) || Math.Abs(fakeVal - decoded) > 1e-6d)
                        return false;
                }
                formattedValue = decoded.ToString("G12", CultureInfo.InvariantCulture);
                return true;
            }
            case ObscuredKind.Bool:
            {
                byte key = keyBytes[0];
                bool decoded;
                if (binding.IsActkBoolLayout)
                {
                    int hidden = BinaryPrimitives.ReadInt32LittleEndian(hiddenBytes);
                    int plain = hidden ^ key;
                    if (plain == 213) decoded = true;
                    else if (plain == 181) decoded = false;
                    else return false;
                }
                else
                {
                    byte plain = (byte)(hiddenBytes[0] ^ key);
                    if (plain == 1) decoded = true;
                    else if (plain == 0) decoded = false;
                    else return false;
                }
                if (fakeActive && binding.FakeValueAddress != 0)
                {
                    byte[]? fakeRaw = reader.Raw(binding.FakeValueAddress, 1);
                    if (fakeRaw == null || (fakeRaw[0] != 0) != decoded)
                        return false;
                }
                formattedValue = decoded ? "true" : "false";
                return true;
            }
            case ObscuredKind.Int16:
            {
                short key = BinaryPrimitives.ReadInt16LittleEndian(keyBytes);
                short hidden = BinaryPrimitives.ReadInt16LittleEndian(hiddenBytes);
                short decoded = (short)(hidden ^ key);
                if (fakeActive && binding.FakeValueAddress != 0)
                {
                    byte[]? fakeRaw = reader.Raw(binding.FakeValueAddress, 2);
                    if (fakeRaw == null || BinaryPrimitives.ReadInt16LittleEndian(fakeRaw) != decoded)
                        return false;
                }
                formattedValue = decoded.ToString(CultureInfo.InvariantCulture);
                return true;
            }
            case ObscuredKind.Byte:
            {
                byte decoded = (byte)(hiddenBytes[0] ^ keyBytes[0]);
                if (fakeActive && binding.FakeValueAddress != 0)
                {
                    byte[]? fakeRaw = reader.Raw(binding.FakeValueAddress, 1);
                    if (fakeRaw == null || fakeRaw[0] != decoded)
                        return false;
                }
                formattedValue = decoded.ToString(CultureInfo.InvariantCulture);
                return true;
            }
            default:
                return false;
        }
    }

    internal static bool TryEncodeForKey(
        ObscuredKind kind,
        string newValueText,
        ReadOnlySpan<byte> cryptoKeyBytes,
        out byte[] encodedHiddenBytes,
        out byte[] plainFakeBytes,
        bool isActkBoolLayout = false)
    {
        encodedHiddenBytes = [];
        plainFakeBytes = [];
        string trimmed = newValueText.Trim();
        int width = ValueByteWidth(kind);
        if (cryptoKeyBytes.Length != width) return false;

        switch (kind)
        {
            case ObscuredKind.Int32:
            {
                if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val))
                    return false;
                int key = BinaryPrimitives.ReadInt32LittleEndian(cryptoKeyBytes);
                encodedHiddenBytes = new byte[4];
                plainFakeBytes = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(encodedHiddenBytes, val ^ key);
                BinaryPrimitives.WriteInt32LittleEndian(plainFakeBytes, val);
                return true;
            }
            case ObscuredKind.UInt32:
            {
                if (!uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint val))
                    return false;
                uint key = BinaryPrimitives.ReadUInt32LittleEndian(cryptoKeyBytes);
                encodedHiddenBytes = new byte[4];
                plainFakeBytes = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(encodedHiddenBytes, val ^ key);
                BinaryPrimitives.WriteUInt32LittleEndian(plainFakeBytes, val);
                return true;
            }
            case ObscuredKind.Int64:
            {
                if (!long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long val))
                    return false;
                long key = BinaryPrimitives.ReadInt64LittleEndian(cryptoKeyBytes);
                encodedHiddenBytes = new byte[8];
                plainFakeBytes = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(encodedHiddenBytes, val ^ key);
                BinaryPrimitives.WriteInt64LittleEndian(plainFakeBytes, val);
                return true;
            }
            case ObscuredKind.UInt64:
            {
                if (!ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong val))
                    return false;
                ulong key = BinaryPrimitives.ReadUInt64LittleEndian(cryptoKeyBytes);
                encodedHiddenBytes = new byte[8];
                plainFakeBytes = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(encodedHiddenBytes, val ^ key);
                BinaryPrimitives.WriteUInt64LittleEndian(plainFakeBytes, val);
                return true;
            }
            case ObscuredKind.Float32:
            {
                if (!float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out float val)
                    || !float.IsFinite(val))
                    return false;
                int key = BinaryPrimitives.ReadInt32LittleEndian(cryptoKeyBytes);
                int bits = BitConverter.SingleToInt32Bits(val);
                encodedHiddenBytes = new byte[4];
                plainFakeBytes = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(encodedHiddenBytes, bits ^ key);
                BinaryPrimitives.WriteSingleLittleEndian(plainFakeBytes, val);
                return true;
            }
            case ObscuredKind.Float64:
            {
                if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double val)
                    || !double.IsFinite(val))
                    return false;
                long key = BinaryPrimitives.ReadInt64LittleEndian(cryptoKeyBytes);
                long bits = BitConverter.DoubleToInt64Bits(val);
                encodedHiddenBytes = new byte[8];
                plainFakeBytes = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(encodedHiddenBytes, bits ^ key);
                BinaryPrimitives.WriteDoubleLittleEndian(plainFakeBytes, val);
                return true;
            }
            case ObscuredKind.Bool:
            {
                bool val;
                if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) || trimmed == "1") val = true;
                else if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase) || trimmed == "0") val = false;
                else return false;
                byte key = cryptoKeyBytes[0];
                plainFakeBytes = [val ? (byte)1 : (byte)0];
                if (isActkBoolLayout)
                {
                    encodedHiddenBytes = new byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(encodedHiddenBytes, (val ? 213 : 181) ^ key);
                }
                else
                {
                    encodedHiddenBytes = [(byte)((val ? 1 : 0) ^ key)];
                }
                return true;
            }
            case ObscuredKind.Int16:
            {
                if (!short.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out short val))
                    return false;
                short key = BinaryPrimitives.ReadInt16LittleEndian(cryptoKeyBytes);
                encodedHiddenBytes = new byte[2];
                plainFakeBytes = new byte[2];
                BinaryPrimitives.WriteInt16LittleEndian(encodedHiddenBytes, (short)(val ^ key));
                BinaryPrimitives.WriteInt16LittleEndian(plainFakeBytes, val);
                return true;
            }
            case ObscuredKind.Byte:
            {
                if (!byte.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte val))
                    return false;
                encodedHiddenBytes = [(byte)(val ^ cryptoKeyBytes[0])];
                plainFakeBytes = [val];
                return true;
            }
            default:
                return false;
        }
    }

    /// <summary>
    /// Executes a guarded write against an <c>Obscured*</c> struct: verifies all context guards,
    /// reads the live <c>currentCryptoKey</c>, writes XOR-encoded <c>hiddenValue</c> AND updates
    /// <c>fakeValue</c> (when present) so ACTk fake-value integrity checks stay consistent, then reads back.
    /// </summary>
    internal static EngineWriteResult ExecuteObscuredWrite(
        IMemorySource source,
        ObscuredBinding binding,
        Godot4TrialTarget target,
        EngineWriteRequest edit,
        Func<Godot4TrialTarget?> resolveFresh)
    {
        var fresh = resolveFresh();
        if (fresh == null)
            return new(false, false, "加密数值对象守卫校验失败（可能已切场景），已取消写入。");

        if (!edit.PreparingLock
            && !string.IsNullOrWhiteSpace(edit.ExpectedValue)
            && !string.Equals(fresh.Storage.Field.Value, edit.ExpectedValue.Trim(), StringComparison.Ordinal))
        {
            return new(false, false, $"加密数值已变为 {fresh.Storage.Field.Value}（与面板读数 {edit.ExpectedValue} 不一致），已取消写入。");
        }

        var reader = new BoundedReader(source, 4 * 1048576, 3);
        if (!TryDecode(reader, binding, out string beforeVal, out _, out byte[] keyBytes))
            return new(false, false, "加密密钥或结构状态校验失败，已拒绝写入。");

        if (!TryEncodeForKey(binding.Kind, edit.NewValue, keyBytes, out byte[] hiddenBytes, out byte[] fakeBytes, binding.IsActkBoolLayout))
            return new(false, false, "目标数值超出加密字段类型范围，未执行写入。");

        if (!source.Write(binding.HiddenValueAddress, hiddenBytes))
            return new(false, false, "写入加密隐藏值失败。");

        if (binding.FakeValueAddress != 0)
            source.Write(binding.FakeValueAddress, fakeBytes);

        var verifyReader = new BoundedReader(source, 4 * 1048576, 3);
        if (!TryDecode(verifyReader, binding, out string afterVal, out _, out _))
            return new(true, false, "加密字段写入后回读校验失败。");

        bool matched = ValuesEqual(binding.Kind, afterVal, edit.NewValue.Trim());
        return new(true, matched, matched
            ? $"已同步写入加密隐藏值与校验值并回读确认：{beforeVal} → {afterVal}。"
            : $"写入后解码回读为 {afterVal}（目标 {edit.NewValue}）。");
    }

    static bool ValuesEqual(ObscuredKind kind, string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        if (kind == ObscuredKind.Bool)
        {
            bool aTrue = a.Equals("true", StringComparison.OrdinalIgnoreCase) || a == "1";
            bool bTrue = b.Equals("true", StringComparison.OrdinalIgnoreCase) || b == "1";
            return aTrue == bTrue;
        }
        if (kind is ObscuredKind.Float32 or ObscuredKind.Float64
            && double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out double da)
            && double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out double db))
            return Math.Abs(da - db) <= 1e-3d;
        return false;
    }
}
