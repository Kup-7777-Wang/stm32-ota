using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Stm32Ota.Core;

public static class SerialPortDiscovery
{
    private const uint Success = 0;
    private const uint FileNotFound = 2;
    private const uint MoreData = 234;

    public static string[] GetPortNames()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134))
            throw new PlatformNotSupportedException("枚举串口需要 Windows 10 1803 或更新版本。");

        uint[] portNumbers = new uint[16];
        uint result;
        uint count;
        while ((result = GetCommPorts(portNumbers, (uint)portNumbers.Length, out count)) == MoreData)
            portNumbers = new uint[count];

        return result switch
        {
            Success => portNumbers.Take((int)count).Distinct().Order()
                .Select(number => "COM" + number.ToString(CultureInfo.InvariantCulture)).ToArray(),
            FileNotFound => [],
            _ => throw new Win32Exception((int)result)
        };
    }

    [DllImport("KernelBase.dll", ExactSpelling = true)]
    private static extern uint GetCommPorts([Out] uint[] portNumbers, uint capacity, out uint count);
}
