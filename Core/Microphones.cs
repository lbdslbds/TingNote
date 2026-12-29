using System.Runtime.InteropServices;
using NAudio.Wave;

namespace TingNote.Core;

public sealed record Microphone(string Id, string Name, int Index);

public static partial class Microphones
{
    // WinMM device numbers change as headsets connect. Persist the audio endpoint ID instead.
    private const uint QueryId = 0x0811, QueryIdSize = 0x0812;

    [LibraryImport("winmm.dll", EntryPoint = "waveInMessage")]
    private static partial uint Message(nint device, uint message, nint data, nuint size);

    private static unsafe string Endpoint(int index)
    {
        uint size = 0;
        if (Message(index, QueryIdSize, (nint)(&size), 0) != 0 || size is < 4 or > 65536 || size % 2 != 0)
            return "";
        char[] buffer = new char[size / 2];
        fixed (char* p = buffer)
            return Message(index, QueryId, (nint)p, size) == 0 ? new string(buffer).TrimEnd('\0') : "";
    }

    public static List<Microphone> List()
    {
        List<Microphone> devices = [];
        int count = WaveIn.DeviceCount;
        for (int index = 0; index < count; index++)
        {
            string id = Endpoint(index);
            string name = WaveIn.GetCapabilities(index).ProductName;
            if (id.Length == 0) id = $"winmm:{index}:{name}";
            devices.Add(new(id, name, index));
        }
        return devices;
    }

    public static IWaveIn Open(string id)
    {
        int number = id.Length == 0 ? -1 : List().FirstOrDefault(d => d.Id == id)?.Index
            ?? throw new InvalidOperationException("所选麦克风已断开，请在左下角重新选择。");
        return new WaveIn
        {
            DeviceNumber = number, WaveFormat = new WaveFormat(StreamingAsr.Rate, 16, 1),
            NumberOfBuffers = 5, BufferMilliseconds = 80
        };
    }
}
