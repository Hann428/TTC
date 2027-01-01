using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CheatL.Core;
// Query the selected process path without requesting memory read/write or enumerating its modules.
public static class ProcessExecutable
{
    public static string Read(int processId)
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("进程路径查询仅支持 Windows。");
        using var handle=OpenProcess(0x1000,false,processId); // PROCESS_QUERY_LIMITED_INFORMATION
        if(handle.IsInvalid)throw new Win32Exception(Marshal.GetLastWin32Error(),"无法核对进程路径");
        var path=new StringBuilder(32768);int capacity=path.Capacity;
        if(!QueryFullProcessImageName(handle,0,path,ref capacity))throw new Win32Exception(Marshal.GetLastWin32Error(),"无法读取可执行路径");
        return path.ToString();
    }
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern SafeProcessHandle OpenProcess(uint access,[MarshalAs(UnmanagedType.Bool)]bool inherit,int processId);
    [DllImport("kernel32.dll",EntryPoint="QueryFullProcessImageNameW",CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool QueryFullProcessImageName(SafeProcessHandle process,int flags,StringBuilder path,ref int size);
}
