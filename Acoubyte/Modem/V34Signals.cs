using System.Numerics;

namespace Acoubyte.Modem;

internal static class V34Signals
{
    private const int Millisecond = ModemProfile.SampleRate / 1000;
    private const int Period = ModemProfile.SampleRate / 150;
    private const int AnswerLead = 20 * Millisecond;
    private const int AnswerSamples = 940 * Millisecond;
    private const int Reversal = 450 * Millisecond;
    private const int LineLead = 20 * Millisecond;
    private const int LineTone = 160 * Millisecond;
    private const int ProbeStart = LineLead + LineTone + 20 * Millisecond;
    private const int FirstProbe = 160 * Millisecond;
    private const int SecondProbe = 280 * Millisecond;
    private const int SyncSymbols = 144;
    private const int PpSymbols = 288;
    private const int TrnSymbols = 512;
    private const double Tau = 2 * Math.PI;
    private static readonly Complex Point0 = new(1 / Math.Sqrt(2), 1 / Math.Sqrt(2));
    private static readonly Complex[] Rotation = [Complex.One, Complex.ImaginaryOne, -Complex.One, -Complex.ImaginaryOne];
    private static readonly int[] ToneSigns =
    [
        0, 1, -1, 1, 1, 1, 0, 1, 0, 1, 1, -1, 0,
        1, 1, -1, 0, 1, -1, 1, -1, -1, -1, -1, 1, 1,
    ];

    private static readonly float[] Answer = MakeAnswer();
    private static readonly float[] CallerLine = MakeLine(false);
    private static readonly float[] AnswerLine = MakeLine(true);
    private static readonly Complex[] CallerTraining = MakeTraining(false);
    private static readonly Complex[] AnswerTraining = MakeTraining(true);
    private static readonly Complex[] BurstTraining = [.. CallerTraining.AsSpan(SyncSymbols, 48), .. CallerTraining.AsSpan(^64)];

    public const int AnswerLength = AnswerLead + AnswerSamples + 40 * Millisecond;
    public const int LineLength = ProbeStart + FirstProbe + SecondProbe + 40 * Millisecond;
    public const int HistoryLength = AnswerLength;
    public const byte Low2400 = 1;
    public const byte High3000 = 2;
    public const byte Wide = 4;
    public const byte DefaultPlan = 0;

    public static ReadOnlySpan<float> Wave(FrameFormat.Signal kind) => kind switch
    {
        FrameFormat.Signal.AnswerTone => Answer,
        FrameFormat.Signal.CallerLine => CallerLine,
        FrameFormat.Signal.AnswerLine => AnswerLine,
        _ => [],
    };

    public static ReadOnlySpan<Complex> Training(FrameFormat.Signal kind) => kind switch
    {
        FrameFormat.Signal.CallerTraining => CallerTraining,
        FrameFormat.Signal.AnswerTraining => AnswerTraining,
        FrameFormat.Signal.Data => BurstTraining,
        _ => [],
    };

    // The steady S segment identifies the phase transition. PP and TRN train the equalizer.
    public static int FirstTrainingSymbol(FrameFormat.Signal kind) => kind is FrameFormat.Signal.CallerTraining
        or FrameFormat.Signal.AnswerTraining ? SyncSymbols + 6 : 8;

    public static bool ValidPlan(byte plan) => plan <= (Low2400 | High3000 | Wide);

    public static bool Alternate(ModemProfile profile, byte plan) => profile.SymbolsPerSecond switch
    {
        2400 => (plan & Low2400) != 0,
        3000 => (plan & High3000) != 0,
        _ => false,
    };

    public static byte Ceiling(byte limit, byte plan) => (plan & Wide) != 0 ? limit : Math.Min(limit, ModemProfile.LegacyCeiling);

    public static bool DetectAnswer(ReadOnlySpan<float> samples)
    {
        if (samples.Length < AnswerLength)
            return false;

        const int Window = 10 * Millisecond;
        const int Windows = 30;
        double envelopeSum = 0;
        Complex envelopeTone = default;
        double signal = 0;
        double power = 0;
        for (int i = 0; i < Windows; i++)
        {
            var block = samples.Slice(AnswerLead + 65 * Millisecond + i * Window, Window);
            Complex carrier = Bin(block, 2100);
            double amplitude = carrier.Magnitude;
            signal += amplitude * amplitude;
            envelopeSum += amplitude;
            envelopeTone += amplitude * Complex.FromPolarCoordinates(1, -Tau * 15 * i * Window / ModemProfile.SampleRate);
            power += Power(block);
        }

        // Correct the short, non-integer number of envelope periods for its DC leakage.
        Complex dc = default;
        for (int i = 0; i < Windows; i++)
            dc += Complex.FromPolarCoordinates(1, -Tau * 15 * i * Window / ModemProfile.SampleRate);
        envelopeTone -= dc * (envelopeSum / Windows);
        Complex before = Bin(samples.Slice(AnswerLead + Reversal - 40 * Millisecond, 20 * Millisecond), 2100);
        Complex after = Bin(samples.Slice(AnswerLead + Reversal + 20 * Millisecond, 20 * Millisecond), 2100);
        double reversal = (before * Complex.Conjugate(after)).Real / Math.Max(1e-10, before.Magnitude * after.Magnitude);
        return power > 1e-6 && signal / (2 * power) > 0.58
            && envelopeTone.Magnitude / Math.Max(1e-10, envelopeSum) > 0.035 && reversal < -0.48;
    }

    public static (bool Measured, byte Plan) MeasureLine(ReadOnlySpan<float> samples, bool answerer)
    {
        if (samples.Length < LineLength)
            return (false, DefaultPlan);

        int roleFrequency = answerer ? 2400 : 1200;
        const int ToneWindow = 30 * Millisecond;
        var early = samples.Slice(LineLead + 25 * Millisecond, ToneWindow);
        var late = samples.Slice(LineLead + 100 * Millisecond, ToneWindow);
        Complex first = Bin(early, roleFrequency);
        Complex second = Bin(late, roleFrequency);
        double tonePower = first.Magnitude * second.Magnitude;
        if (tonePower < 0.4 * (Power(early) + Power(late))
            || (first * Complex.Conjugate(second)).Real > -0.30 * tonePower)
            return (false, DefaultPlan);

        Span<double> high = stackalloc double[ToneSigns.Length];
        Span<double> low = stackalloc double[ToneSigns.Length];
        MeasureTones(samples.Slice(ProbeStart + 3 * Period, 18 * Period), high);
        MeasureTones(samples.Slice(ProbeStart + FirstProbe + 7 * Period, 24 * Period), low);
        double nominal = (low[7] + low[9] + low[10] + low[11] + low[13] + low[14]) / 6;
        double quiet = (low[6] + low[8] + low[12] + low[16]) / 4;
        double highPower = (high[7] + high[9] + high[10] + high[11] + high[13] + high[14]) / 6;
        if (nominal < 1e-8 || nominal < 5 * quiet || highPower < 1.35 * nominal || highPower > 15 * nominal)
            return (false, DefaultPlan);

        double lowBand = (low[3] + low[4] + low[5]) / 3;
        double upperBand = (low[18] + low[19] + low[20]) / 3;
        double lowEdge = (low[2] + low[3] + low[4]) / 3;
        double highEdge = (low[21] + low[22] + low[23]) / 3;
        byte plan = DefaultPlan;
        if (lowBand > 0.3 * nominal && upperBand < 0.35 * lowBand)
            plan |= Low2400;
        if (highEdge > 0.30 * nominal && lowEdge < 0.25 * highEdge)
            plan |= High3000;
        if (highEdge > 0.10 * nominal && lowEdge > ((plan & High3000) != 0 ? 0.035 : 0.10) * nominal)
            plan |= Wide;
        return (true, plan);
    }

    private static float[] MakeAnswer()
    {
        var result = new float[AnswerLength];
        for (int i = 0; i < AnswerSamples; i++)
        {
            double time = (double)i / ModemProfile.SampleRate;
            int sign = (i / Reversal & 1) == 0 ? 1 : -1;
            double envelope = 1 + 0.2 * Math.Cos(Tau * 15 * time);
            result[AnswerLead + i] = (float)(0.42 * sign * envelope * Math.Sin(Tau * 2100 * time) * Ramp(i, AnswerSamples));
        }

        return result;
    }

    private static float[] MakeLine(bool answerer)
    {
        var result = new float[LineLength];
        for (int i = 0; i < LineTone; i++)
        {
            double time = (double)i / ModemProfile.SampleRate;
            int sign = i < LineTone / 2 ? 1 : -1;
            double tone = 0.39 * sign * Math.Sin(Tau * (answerer ? 2400 : 1200) * time);
            if (answerer)
                tone += 0.16 * Math.Sin(Tau * 1800 * time);
            result[LineLead + i] = (float)(tone * Ramp(i, LineTone));
        }

        var comb = new double[Period];
        for (int i = 0; i < comb.Length; i++)
        for (int tone = 1; tone < ToneSigns.Length; tone++)
            comb[i] += ToneSigns[tone] * Math.Cos(Tau * tone * i / Period);
        double amplitude = 0.76 / comb.Max(Math.Abs);
        for (int i = 0; i < FirstProbe; i++)
            result[ProbeStart + i] = (float)(amplitude * comb[i % Period]);
        amplitude *= Math.Pow(10, -6 / 20.0);
        for (int i = 0; i < SecondProbe; i++)
            result[ProbeStart + FirstProbe + i] = (float)(amplitude * comb[i % Period]);
        return result;
    }

    private static Complex[] MakeTraining(bool answerer)
    {
        var result = new Complex[SyncSymbols + PpSymbols + TrnSymbols];
        for (int i = 0; i < SyncSymbols; i++)
            result[i] = Point0 * Rotation[(i & 1) + (i < 128 ? 0 : 2)];

        for (int i = 0; i < PpSymbols; i++)
        {
            int k = i / 4;
            int phase = k * (i % 4) + (k % 3 == 1 ? 4 : 0);
            result[SyncSymbols + i] = Complex.FromPolarCoordinates(1, Math.PI * (phase % 12) / 6);
        }

        uint state = 0;
        int tap = answerer ? 5 : 18;
        for (int i = 0; i < TrnSymbols; i++)
        {
            int first = ScrambleOne(ref state, tap);
            int second = ScrambleOne(ref state, tap);
            result[SyncSymbols + PpSymbols + i] = Point0 * Complex.Conjugate(Rotation[first | (second << 1)]);
        }

        return result;
    }

    private static int ScrambleOne(ref uint state, int tap)
    {
        uint bit = 1 ^ ((state >> (tap - 1)) & 1) ^ ((state >> 22) & 1);
        state = (state << 1) | bit;
        return (int)bit;
    }

    private static void MeasureTones(ReadOnlySpan<float> samples, Span<double> powers)
    {
        for (int tone = 1; tone < powers.Length; tone++)
        {
            Complex amplitude = Bin(samples, tone * 150);
            powers[tone] = amplitude.Real * amplitude.Real + amplitude.Imaginary * amplitude.Imaginary;
        }
    }

    private static Complex Bin(ReadOnlySpan<float> samples, int hz)
    {
        Complex phase = Complex.One;
        Complex rotation = Complex.FromPolarCoordinates(1, -Tau * hz / ModemProfile.SampleRate);
        Complex sum = default;
        foreach (float sample in samples)
        {
            sum += sample * phase;
            phase *= rotation;
        }

        return sum * (2.0 / samples.Length);
    }

    private static double Power(ReadOnlySpan<float> samples)
    {
        double sum = 0;
        foreach (float sample in samples)
            sum += sample * sample;
        return sum / samples.Length;
    }

    private static double Ramp(int index, int length) => Math.Min(1, Math.Min(index, length - 1 - index) / (4.0 * Millisecond));
}
