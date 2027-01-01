using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CheatL.Core.SaveFiles;

internal sealed class WindowsPlayerPrefsBackend : IPlayerPrefsBackend
{
    const uint OpenLink = 0x8;
    const uint QueryValue = 0x1, SetValue = 0x2, EnumerateSubkeys = 0x8;
    const int Success = 0, NotFound = 2, NoMoreItems = 259;
    static readonly nint CurrentUser = unchecked((nint)(int)0x80000001);

    public IPlayerPrefsKey Open(UnityPlayerPrefsTarget target, bool writable)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("PlayerPrefs 注册表仅支持 Windows。");
        UnityPlayerPrefsStore.ValidateTarget(target);
        using var software = OpenPart(CurrentUser, "Software", QueryValue | EnumerateSubkeys);
        using var company = OpenPart(software.DangerousGetHandle(), target.Company, QueryValue | EnumerateSubkeys);
        return new Key(OpenPart(company.DangerousGetHandle(), target.Product, QueryValue | (writable ? SetValue : 0)));
    }

    static SafeRegistryHandle OpenPart(nint parent, string name, uint rights)
    {
        // OPEN_LINK keeps a link handle at the current component so no lookup can cross its target.
        int result = RegOpenKeyEx(parent, name, OpenLink, rights, out var key);
        if (result != Success)
        {
            key?.Dispose();
            throw AccessFailure(result);
        }
        uint length = 0;
        result = RegQueryValueEx(key, "SymbolicLinkValue", 0, out _, null, ref length);
        if (result == NotFound) return key;
        key.Dispose();
        if (result == Success) throw new InvalidDataException("不读取或修改含符号链接的注册表位置。");
        throw AccessFailure(result);
    }

    static IOException AccessFailure(int code) => new($"无法访问所选 PlayerPrefs 键或数据超出上限（Windows 错误 {code}）。");

    sealed class Key(SafeRegistryHandle key) : IPlayerPrefsKey
    {
        public IReadOnlyList<PlayerPrefsValue> Read()
        {
            var values = new List<PlayerPrefsValue>();
            var name = new StringBuilder(513);
            var data = new byte[UnityPlayerPrefsStore.MaximumValueBytes];
            int total = 0;
            for (uint index = 0; index <= UnityPlayerPrefsStore.MaximumValues; index++)
            {
                name.Clear();
                uint nameLength = (uint)name.Capacity, dataLength = (uint)data.Length;
                int result = RegEnumValue(key, index, name, ref nameLength, 0, out uint kind, data, ref dataLength);
                if (result == NoMoreItems) return values;
                if (result != Success) throw AccessFailure(result);
                if (index == UnityPlayerPrefsStore.MaximumValues || (total += (int)dataLength) > 512 * 1024)
                    throw new InvalidDataException("PlayerPrefs 含过多值或数据超出上限。");
                values.Add(new(name.ToString(), kind, data[..(int)dataLength]));
            }
            return values;
        }

        public PlayerPrefsValue? ReadValue(string name)
        {
            var data = new byte[UnityPlayerPrefsStore.MaximumValueBytes];
            uint length = (uint)data.Length;
            int result = RegQueryValueEx(key, name, 0, out uint kind, data, ref length);
            if (result == NotFound) return null;
            if (result != Success) throw AccessFailure(result);
            return new(name, kind, data[..(int)length]);
        }

        public void WriteValue(PlayerPrefsValue value)
        {
            if (ReadValue(value.Name) is not { } existing || existing.Kind != value.Kind)
                throw new InvalidDataException("原 PlayerPrefs 值不存在或类型变化，未写入。");
            int result = RegSetValueEx(key, value.Name, 0, value.Kind, value.Bytes, (uint)value.Bytes.Length);
            if (result != Success) throw AccessFailure(result);
        }

        public void Dispose() => key.Dispose();
    }

    [DllImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int RegOpenKeyEx(nint key, string name, uint options, uint access, out SafeRegistryHandle result);

    [DllImport("advapi32.dll", EntryPoint = "RegEnumValueW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int RegEnumValue(SafeRegistryHandle key, uint index, StringBuilder name, ref uint nameLength,
        nint reserved, out uint kind, [Out] byte[] data, ref uint length);

    [DllImport("advapi32.dll", EntryPoint = "RegQueryValueExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int RegQueryValueEx(SafeRegistryHandle key, string name, nint reserved, out uint kind,
        [Out] byte[]? data, ref uint length);

    [DllImport("advapi32.dll", EntryPoint = "RegSetValueExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int RegSetValueEx(SafeRegistryHandle key, string name, uint reserved, uint kind, byte[] data, uint length);
}
