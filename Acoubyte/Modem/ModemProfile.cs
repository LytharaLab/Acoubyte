namespace Acoubyte.Modem;

public sealed record ModemProfile(byte Id, string Name, int SymbolsPerSecond, int BitsPerSymbol,
    bool Punctured, int PayloadBytes, double TrainingLimit)
{
    public const int SampleRate = 12000;
    public const int MaxFrameBytes = 1200;
    internal const byte LegacyCeiling = 4;
    internal const byte Fastest = 6;
    internal const byte Rescue = 7;

    public static IReadOnlyList<ModemProfile> All { get; } = Array.AsReadOnly<ModemProfile>(
    [
        new(0, "8-FSK", 200, 3, false, 80, 0.65),
        new(1, "QPSK · 1200", 1200, 2, false, 164, 0.20),
        new(2, "QPSK · 2400", 2400, 2, false, 336, 0.18),
        new(3, "16-QAM", 2400, 4, true, 672, 0.037),
        new(4, "64-QAM", 2400, 6, true, 1120, 0.009),
        new(5, "64-QAM · 3000", 3000, 6, true, 1120, 0.007),
        new(6, "256-QAM · 3000", 3000, 8, true, 1120, 0.002),
        new(Rescue, "2-FSK 兜底", SampleRate / RescueFraming.SamplesPerSymbol, 1, false, 48, 0.75),
    ]);

    public int SamplesPerSymbol => SampleRate / SymbolsPerSecond;

    internal bool HasAlternateCarrier => SymbolsPerSecond is 2400 or 3000;

    internal int CarrierHz(bool alternate) => alternate ? SymbolsPerSecond switch
    {
        2400 => 1600,
        3000 => 2000,
        _ => 1800,
    } : 1800;

    public double CodedBitsPerSecond => SymbolsPerSecond * BitsPerSymbol * (Punctured ? 0.75 : 0.5)
        * (Id is 0 or Rescue ? 1 : 32.0 / 35);
}
