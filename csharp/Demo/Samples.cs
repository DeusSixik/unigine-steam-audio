/// <summary>Makes the sounds of the demo and the self-test, so that no sound files have to be shipped.</summary>
static class Samples
{
    const int Rate = 48000;

    /// <returns>A temporary folder of this process; removed on exit.</returns>
    public static string Create()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"rake_audio_{Environment.ProcessId}");
        Directory.CreateDirectory(folder);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(folder, true); } catch (IOException) { } };

        var random = new Random(1);
        float low = 0;
        float Noise() => random.NextSingle() * 2 - 1;
        // A scream: a rough buzz with noise. Mostly above 500 Hz, because ears cannot tell where bass comes from.
        Write(Path.Combine(folder, "roar.wav"), 1.7f, t =>
        {
            float buzz = t * (700 + 60 * MathF.Sin(t * 5)) % 1 * 2 - 1;
            float envelope = MathF.Min(t * 20, 1) * MathF.Min((1.7f - t) * 4, 1);
            return (buzz * 0.35f + Noise() * 0.25f) * (0.7f + 0.3f * MathF.Sin(t * 170)) * envelope;
        });
        Write(Path.Combine(folder, "click.wav"), 0.1f, t => Noise() * 0.6f * MathF.Exp(-t * 60));
        Write(Path.Combine(folder, "steps.wav"), 0.6f, t => Noise() * 0.5f * MathF.Exp(-(t % 0.3f) * 40));
        Write(Path.Combine(folder, "wind.wav"), 6, t => (low += (Noise() - low) * 0.02f) * (1.5f + MathF.Sin(t * MathF.PI * 2 / 6)));
        return folder;
    }

    static void Write(string path, float seconds, Func<float, float> sample)
    {
        int n = (int)(Rate * seconds);
        using var w = new BinaryWriter(File.Create(path));
        w.Write("RIFF"u8); w.Write(36 + n * 2); w.Write("WAVEfmt "u8);
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(n * 2);
        for (int i = 0; i < n; i++) w.Write((short)(32000 * Math.Clamp(sample(i / (float)Rate), -1, 1)));
    }
}
