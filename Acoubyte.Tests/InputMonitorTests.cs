using Acoubyte.Audio;
using NAudio.Wave;
using Xunit;

namespace Acoubyte.Tests;

public sealed class InputMonitorTests
{
    [Fact]
    public void CaptureMonitoringPlaysSamplesAndFillsUnderrunsWithPcmSilence()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var format = new PcmFormat(new WaveFormat(8000, 8, 2));
        var monitor = new WasapiMonitor.CaptureProvider(8000, format);
        var output = new byte[8];
        monitor.Push([0.5f, -0.5f]);
        Assert.Equal(output.Length, monitor.Read(output, 0, output.Length));
        Assert.Equal(new byte[] { 192, 192, 64, 64, 128, 128, 128, 128 }, output);
    }

    [Fact]
    public void CaptureMonitorBufferStaysBoundedWhenTheSpeakerStopsReading()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var format = new PcmFormat(new WaveFormat(8000, 16, 1));
        var monitor = new WasapiMonitor.CaptureProvider(8000, format);
        var capture = Enumerable.Repeat(0.5f, 8000).ToArray();
        for (int i = 0; i < 4; i++)
            monitor.Push(capture);
        var output = new byte[8000];
        monitor.Read(output, 0, output.Length);
        float[] samples = format.ReadMono(output);
        Assert.All(samples.Take(2000), sample => Assert.Equal(0.5f, sample));
        Assert.All(samples.Skip(2000), sample => Assert.Equal(0, sample));
    }
}
