using System.Diagnostics;
using System.IO.Ports;

namespace Stm32Ota.Core;

public static class F103SerialProbe
{
    private const int ReadTimeoutMs = 2000;

    public static string Check(string portName) => Exchange(portName, port =>
    {
        port.Write("?");
        string reply = port.ReadLine();
        if (!string.Equals(reply, "F103_BOOT OK", StringComparison.Ordinal))
            throw new InvalidDataException("收到串口数据，但应答与 F103 测试固件不匹配。");
        return reply;
    });

    public static F103BootInfo ReadInfo(string portName) => Exchange(portName, port =>
    {
        byte sequence = (byte)Random.Shared.Next(256);
        byte[] request = BootInfoFrame.CreateRequest(sequence);
        port.Write(request, 0, request.Length);

        var deadline = Stopwatch.StartNew();
        var frame = new byte[BootInfoFrame.ReplySize];
        int received = 0;
        while (received < frame.Length)
        {
            int remaining = ReadTimeoutMs - (int)deadline.ElapsedMilliseconds;
            if (remaining <= 0)
                throw new TimeoutException();

            port.ReadTimeout = remaining;
            received += port.Read(frame, received, frame.Length - received);
        }

        return BootInfoFrame.ParseReply(frame, sequence);
    });

    private static T Exchange<T>(string portName, Func<SerialPort, T> request)
    {
        using var port = new SerialPort(portName, 115200, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            ReadTimeout = ReadTimeoutMs,
            WriteTimeout = 1000,
            NewLine = "\r\n"
        };

        try
        {
            port.Open();
        }
        catch (UnauthorizedAccessException error)
        {
            throw new IOException($"无法打开 {portName}。请检查是否被串口助手或其他程序占用。", error);
        }

        port.DiscardInBuffer();
        try
        {
            return request(port);
        }
        catch (TimeoutException error)
        {
            throw new IOException($"{portName} 串口收发超时。请确认 F103 已运行对应的固件。", error);
        }
    }
}
