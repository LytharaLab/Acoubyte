using System.Runtime.Versioning;

namespace Acoubyte.Audio;

internal interface IMeteredAudioDuplex : IProgressAudioDuplex
{
    SpectrumMeter InputMeter { get; }

    SpectrumMeter OutputMeter { get; }

    int CaptureRate { get; }

    [SupportedOSPlatform("windows")]
    void SetMonitor(WasapiMonitor? monitor, bool input);
}
