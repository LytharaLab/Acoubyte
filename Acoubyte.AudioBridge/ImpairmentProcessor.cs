using System.Numerics;
using Acoubyte.Audio;

namespace Acoubyte.AudioBridge;

internal sealed class ImpairmentProcessor
{
    private const int Rate = PcmWebSocket.SampleRate;
    private const double DriftHeadroom = Rate * 0.15;
    private readonly Random random;
    private readonly double gain;
    private readonly Biquad? highpass;
    private readonly Biquad? lowpass;
    private readonly Biquad? notch;
    private readonly double echo;
    private readonly double reflection;
    private readonly int echoDelay;
    private readonly int reflectionDelay;
    private readonly float[] echoHistory;
    private readonly double white;
    private readonly double pink;
    private readonly double hum;
    private readonly double humStep;
    private readonly double tone;
    private readonly double toneStep;
    private readonly double impulse;
    private readonly double impulseChance;
    private readonly double fade;
    private readonly double fadeStep;
    private readonly double compressorThreshold;
    private readonly double compressorRatio;
    private readonly double clip;
    private readonly int quantization;
    private readonly double baseDelay;
    private readonly double jitter;
    private readonly double clockStep;
    private readonly float[] timeline;
    private readonly double loss;
    private readonly double burstChance;
    private readonly int burstFrames;
    private readonly bool mute;
    private readonly double[] pinkRows = new double[8];
    private double pinkSum;
    private uint pinkCounter;
    private int echoPosition;
    private int position;
    private int quietSamples;
    private int burstRemaining;
    private double drift;
    private double humPhase;
    private double tonePhase;
    private double fadePhase;

    public ImpairmentProcessor(ImpairmentSettings settings)
    {
        random = new Random((int)settings["seed"]);
        gain = Math.Pow(10, settings["gainDb"] / 20) * (settings["invert"] == 0 ? 1 : -1);
        highpass = Biquad.Create(settings["highpassHz"], Math.Sqrt(0.5), Filter.HighPass);
        lowpass = Biquad.Create(settings["lowpassHz"], Math.Sqrt(0.5), Filter.LowPass);
        notch = Biquad.Create(settings["notchHz"], settings["notchQ"], Filter.Notch);
        echo = settings["echoPct"] / 100;
        reflection = settings["reflectionPct"] / 100;
        echoDelay = echo == 0 ? 0 : (int)ToSamples(settings["echoMs"]);
        reflectionDelay = reflection == 0 ? 0 : (int)ToSamples(settings["reflectionMs"]);
        echoHistory = new float[Math.Max(echoDelay, reflectionDelay) + 1];
        white = settings["whitePct"] / 100;
        pink = settings["pinkPct"] / 100;
        hum = settings["humPct"] / 100;
        humStep = Math.Tau * settings["humHz"] / Rate;
        tone = settings["tonePct"] / 100;
        toneStep = Math.Tau * settings["toneHz"] / Rate;
        impulse = settings["impulsePct"] / 100;
        impulseChance = settings["impulsesPerSecond"] / Rate;
        fade = settings["fadePct"] / 100;
        fadeStep = Math.Tau * settings["fadeHz"] / Rate;
        compressorThreshold = Math.Pow(10, settings["compressThresholdDb"] / 20);
        compressorRatio = settings["compressRatio"];
        clip = settings["clip"] == 0 ? 1 : settings["clip"] / 100;
        quantization = settings["bits"] == 0 ? 0 : (1 << ((int)settings["bits"] - 1)) - 1;
        baseDelay = ToSamples(settings["delayMs"]);
        jitter = ToSamples(settings["jitterMs"]);
        clockStep = -settings["clockPpm"] / 1_000_000;
        timeline = new float[2 + (int)Math.Ceiling(baseDelay + jitter + (clockStep == 0 ? 0 : 2 * DriftHeadroom))];
        loss = settings["lossPct"] / 100;
        burstChance = settings["burstPct"] / 100;
        burstFrames = (int)settings["burstMs"] / PcmWebSocket.FrameMilliseconds;
        mute = settings["mute"] != 0;
    }

    public (bool Dropped, int Clipped) Process(Span<float> frame)
    {
        if (burstRemaining == 0 && burstChance != 0 && random.NextDouble() < burstChance)
            burstRemaining = burstFrames;
        bool dropped = burstRemaining > 0 || (loss != 0 && random.NextDouble() < loss);
        if (burstRemaining > 0)
            burstRemaining--;
        double frameDelay = Math.Max(0, baseDelay + (jitter == 0 ? 0 : jitter * Bipolar()));
        int clipped = 0;
        foreach (ref float sample in frame)
        {
            double signal = sample * gain;
            if (highpass is not null)
                signal = highpass.Apply(signal);
            if (lowpass is not null)
                signal = lowpass.Apply(signal);
            if (notch is not null)
                signal = notch.Apply(signal);
            echoHistory[echoPosition] = (float)signal;
            signal += echo * echoHistory[(echoPosition + echoHistory.Length - echoDelay) % echoHistory.Length]
                + reflection * echoHistory[(echoPosition + echoHistory.Length - reflectionDelay) % echoHistory.Length];
            if (++echoPosition == echoHistory.Length)
                echoPosition = 0;
            if (fade != 0)
                signal *= 1 - fade * (0.5 + 0.5 * Oscillate(ref fadePhase, fadeStep));
            if (white != 0)
                signal += white * Math.Sqrt(3) * Bipolar();
            if (pink != 0)
                signal += pink * PinkNoise();
            if (hum != 0)
            {
                double harmonic = Math.Sin(2 * humPhase);
                signal += hum * (Oscillate(ref humPhase, humStep) + 0.25 * harmonic);
            }
            if (tone != 0)
                signal += tone * Oscillate(ref tonePhase, toneStep);
            if (impulse != 0 && random.NextDouble() < impulseChance)
                signal += random.Next(2) == 0 ? -impulse : impulse;
            if (compressorRatio > 1 && Math.Abs(signal) > compressorThreshold)
                signal = Math.CopySign(compressorThreshold * Math.Pow(Math.Abs(signal) / compressorThreshold, 1 / compressorRatio), signal);

            timeline[position] = (float)signal;
            double delay = frameDelay + ClockDelay(sample);
            int whole = (int)delay;
            int recent = (position + timeline.Length - whole) % timeline.Length;
            int older = (recent + timeline.Length - 1) % timeline.Length;
            double fraction = delay - whole;
            signal = timeline[recent] * (1 - fraction) + timeline[older] * fraction;
            if (++position == timeline.Length)
                position = 0;

            if (Math.Abs(signal) > clip)
            {
                signal = Math.CopySign(clip, signal);
                clipped++;
            }
            if (quantization != 0)
                signal = Math.Round(signal * quantization) / quantization;
            sample = dropped || mute ? 0 : (float)signal;
        }
        return (dropped, clipped);
    }

    private double ClockDelay(float input)
    {
        if (clockStep == 0)
            return 0;
        int quietLimit = timeline.Length + echoHistory.Length + Rate / 2;
        quietSamples = Math.Abs(input) > 0.00001f ? 0 : Math.Min(quietLimit, quietSamples + 1);
        if (quietSamples >= quietLimit || Math.Abs(drift + clockStep) >= DriftHeadroom)
            drift = 0;
        else
            drift += clockStep;
        return DriftHeadroom + drift;
    }

    private double PinkNoise()
    {
        int index = BitOperations.TrailingZeroCount(++pinkCounter);
        if (index < pinkRows.Length)
        {
            pinkSum -= pinkRows[index];
            pinkRows[index] = Bipolar();
            pinkSum += pinkRows[index];
        }
        return (pinkSum + Bipolar()) / Math.Sqrt(3);
    }

    private double Bipolar() => 2 * random.NextDouble() - 1;

    private static double ToSamples(double milliseconds) => Rate * milliseconds / 1000;

    private static double Oscillate(ref double phase, double step)
    {
        double result = Math.Sin(phase);
        phase += step;
        if (phase >= Math.Tau)
            phase -= Math.Tau;
        return result;
    }

    private enum Filter { HighPass, LowPass, Notch }

    private sealed class Biquad(double b0, double b1, double b2, double a1, double a2)
    {
        private double z1;
        private double z2;

        public static Biquad? Create(double hz, double q, Filter filter)
        {
            if (hz == 0)
                return null;
            double angle = Math.Tau * hz / Rate;
            double cosine = Math.Cos(angle);
            double alpha = Math.Sin(angle) / (2 * q);
            double a0 = 1 + alpha;
            (double edge, double center) = filter switch
            {
                Filter.HighPass => ((1 + cosine) / 2, -(1 + cosine)),
                Filter.LowPass => ((1 - cosine) / 2, 1 - cosine),
                _ => (1, -2 * cosine),
            };
            return new Biquad(edge / a0, center / a0, edge / a0, -2 * cosine / a0, (1 - alpha) / a0);
        }

        public double Apply(double sample)
        {
            double result = b0 * sample + z1;
            z1 = b1 * sample - a1 * result + z2;
            z2 = b2 * sample - a2 * result;
            return result;
        }
    }
}
