using AiVisionStudio.Services;

public sealed class MockGpio : IGpioBoard
{
    public static int Opens, Closes;
    public static bool[] Outputs = new bool[32];
    public void Open(int number)
    {
        if (number != 3) throw new ArgumentException("wrong board");
        Opens++;
    }
    public bool ReadInput(int channel) => channel == 8;
    public bool ReadOutput(int channel) => Outputs[channel];
    public void WriteOutput(int channel, bool value) => Outputs[channel] = value;
    public void Dispose() => Closes++;
}

namespace Automation.BDaq
{
    public record DeviceInformation(int Number);
    public class InstantDiCtrl : IDisposable
    {
        public DeviceInformation SelectedDevice { get; set; }
        public virtual int Read(int start, int count, byte[] buffer)
        {
            if (SelectedDevice.Number != 3 || start != 0 || count != 2) return -1;
            buffer[1] = 1;
            return 0;
        }
        public void Dispose() { }
    }
    public sealed class InstantDoCtrl : InstantDiCtrl
    {
        public static byte[] Ports = [0x55, 0x80];
        public override int Read(int start, int count, byte[] buffer)
        {
            Array.Copy(Ports, start, buffer, 0, count);
            return 0;
        }
        public int WriteBit(int port, int bit, byte high)
        {
            Ports[port] = (byte)((Ports[port] & ~(1 << bit)) | (high << bit));
            return 0;
        }
    }
}
