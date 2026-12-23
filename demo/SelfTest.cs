using System.Diagnostics;
using System.Numerics;
using RakeAudio;

/// <summary>Renders without an audio device and checks the numbers.</summary>
static class SelfTest
{
    const int Rate = 48000, Frame = 512;
    static int failures;

    /// <param name="part">sound, paths, threads or null for everything. Parts can run at the same time.</param>
    /// <param name="extra">Folder with your own sounds to try to load.</param>
    public static int Run(string sounds, string? part = null, string? extra = null)
    {
        if (part is null or "sound") Sound(sounds, extra);
        if (part is null or "paths")
        {
            Audio.Init(Rate, Frame, useDevice: false);
            MinDistances(new AudioClip(Path.Combine(sounds, "roar.wav")));
            Paths(new AudioClip(Path.Combine(sounds, "roar.wav")));
            Audio.Shutdown();
        }
        if (part is null or "threads")
        {
            Threaded(sounds);
            ThreadedPaths(sounds);
        }
        Console.WriteLine(failures == 0 ? "\nВсе проверки пройдены" : $"\nПровалено: {failures}");
        return failures == 0 ? 0 : 1;
    }

    static void Sound(string sounds, string? extra)
    {
        Audio.Init(Rate, Frame, useDevice: false);
        try
        {
            Audio.SetListener(Vector3.Zero, Vector3.UnitY, Vector3.UnitZ);
            var clip = new AudioClip(Path.Combine(sounds, "roar.wav"));
            Check("длина клипа 1,7 с", MathF.Abs(clip.Length - 1.7f) < 0.01f, clip.Length);

            var fromMemory = new AudioClip(File.ReadAllBytes(Path.Combine(sounds, "roar.wav")));
            Check("из памяти тот же клип", fromMemory.Length == clip.Length, fromMemory.Length);

            var right = Measure(clip, new(3, 0, 0));
            var left = Measure(clip, new(-3, 0, 0));
            var front = Measure(clip, new(0, 3, 0));
            var back = Measure(clip, new(0, -3, 0));
            Check("справа громче правое ухо, дБ", Db(right.R / right.L) > 3, Db(right.R / right.L));
            Check("слева громче левое ухо, дБ", Db(left.L / left.R) > 3, Db(left.L / left.R));
            Check("спереди уши равны, дБ", MathF.Abs(Db(front.L / front.R)) < 1.5f, Db(front.L / front.R));
            Check("перед и зад звучат по-разному", Difference(front.Data, back.Data) > 0.1f, Difference(front.Data, back.Data));
            var above = Measure(clip, new(0, 0.01f, 3));
            Check("верх и перед звучат по-разному", Difference(front.Data, above.Data) > 0.1f, Difference(front.Data, above.Data));

            Audio.SetListener(Vector3.Zero, -Vector3.UnitX, Vector3.UnitZ);
            var turned = Measure(clip, new(0, 3, 0));
            Check("повернулись влево: звук справа, дБ", Db(turned.R / turned.L) > 3, Db(turned.R / turned.L));
            Audio.SetListener(Vector3.Zero, Vector3.UnitY, Vector3.UnitZ);

            var far = Measure(clip, new(0, 12, 0));
            Check("в 4 раза дальше: тише на 12+ дБ", Db(front.Total / far.Total) is > 11 and < 18, Db(front.Total / far.Total));

            Audio.WallMuffling = 1;
            var wall = AudioMesh.Box(new(-5, 1.4f, -5), new(5, 1.6f, 5), AudioMaterial.Concrete);
            var blocked = Measure(clip, new(0, 3, 0));
            Check("за бетонной стеной тише, дБ", Db(front.Total / blocked.Total) > 20, Db(front.Total / blocked.Total));
            Check("видимость за стеной 0", blocked.Visibility < 0.01f, blocked.Visibility);
            Walls(clip, front);
            wall.Dispose();
            var reopened = Measure(clip, new(0, 3, 0));
            Check("стену убрали: громкость вернулась, дБ", MathF.Abs(Db(front.Total / reopened.Total)) < 0.1f, Db(front.Total / reopened.Total));

            Playback(clip);
            Seams("щелчки без эха");
            Echo(sounds);
            if (extra is not null) AllClips(extra);
            Load(clip);
        }
        finally
        {
            Audio.Shutdown();
        }
        Reinit();
    }

    static void Playback(AudioClip clip)
    {
        using var s = new AudioSource();
        s.Position = new(0, 2, 0);
        s.Play(clip);
        Render(1.0f);
        Check("клип ещё играет через 1 с", s.IsPlaying, 1);
        Render(1.0f);
        Check("клип закончился через 2 с", !s.IsPlaying, 2);
        s.Play(clip, loop: true);
        Render(5.0f);
        Check("зацикленный играет через 5 с", s.IsPlaying, 5);
        s.Stop();
        Render(0.1f);
        Check("после Stop тишина", Rms(Render(0.1f)) < 1e-5f, 0);
    }

    // A steady tone shows any click on movement, looping, restart, stop or disposal as a jump between samples.
    static void Seams(string name)
    {
        string path = Path.Combine(Path.GetTempPath(), $"rake_tone_{Environment.ProcessId}.wav");
        WriteTone(path, 200, 1.0f);
        try
        {
            var tone = new AudioClip(path);
            // Quiet enough not to reach the limit even with the echo.
            var s = new AudioSource { MinDistance = 3, Volume = 0.3f };
            s.Play(tone, loop: true);
            float previous = 0, jump = 0, peak = 0;
            for (int i = 0; i < 400; i++)
            {
                float t = i * Frame / (float)Rate;
                if (i < 380) s.Position = new(3 * MathF.Sin(t * 2), 3 * MathF.Cos(t * 2), 0);
                if (i is 100 or 300) s.Play(tone, loop: true);
                if (i == 200) s.Stop();
                if (i == 380) s.Dispose();
                Audio.Update();
                var block = new float[Frame * 2];
                Audio.Render(block);
                for (int k = 0; k < block.Length; k += 2)
                {
                    if (i > 1) jump = MathF.Max(jump, MathF.Abs(block[k] - previous));
                    previous = block[k];
                    peak = MathF.Max(peak, MathF.Abs(block[k]));
                }
            }
            float smooth = peak * 2 * MathF.PI * 200 / Rate;
            Check($"{name}: скачок к норме", jump < smooth * 2, jump / smooth);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Called with the 2 x 10 cm concrete wall of the caller in place.
    static void Walls(AudioClip clip, Result front)
    {
        Audio.WallMuffling = 0.4f;
        float concrete = Db(front.Total / Measure(clip, new(0, 3, 0)).Total);
        Check("мягкая бетонная стена, дБ", concrete is > 20 and < 40, concrete);
        Audio.WallMuffling = 0;
        float none = Db(front.Total / Measure(clip, new(0, 3, 0)).Total);
        Check("WallMuffling 0: стены не глушат, дБ", MathF.Abs(none) < 0.5f, none);
        Audio.WallMuffling = 0.4f;
    }

    static float WallLoss(AudioClip clip, AudioMaterial material)
    {
        float open = Measure(clip, new(0, 3, 0)).Total;
        using var wall = AudioMesh.Box(new(-5, 1.4f, -5), new(5, 1.6f, 5), material);
        return Db(open / Measure(clip, new(0, 3, 0)).Total);
    }

    static List<AudioMesh> Room(float half, float height, bool closed = true)
    {
        const float d = 0.2f;
        float h = half + d, top = height - 1.5f, floor = -1.5f;
        var parts = new List<AudioMesh> { AudioMesh.Box(new(-h, -h, floor - d), new(h, h, floor), AudioMaterial.Concrete) };
        if (!closed) return parts;
        parts.Add(AudioMesh.Box(new(-h, -h, top), new(h, h, top + d), AudioMaterial.Concrete));
        parts.Add(AudioMesh.Box(new(-h, -h, floor), new(-half, h, top), AudioMaterial.Concrete));
        parts.Add(AudioMesh.Box(new(half, -h, floor), new(h, h, top), AudioMaterial.Concrete));
        parts.Add(AudioMesh.Box(new(-half, -h, floor), new(half, -half, top), AudioMaterial.Concrete));
        parts.Add(AudioMesh.Box(new(-half, half, floor), new(half, h, top), AudioMaterial.Concrete));
        return parts;
    }

    // Energy that is still heard after a short sound has ended, and how long it takes to fall by 20 dB.
    static (float Tail, float Decay, float Total) Tail(AudioClip click, float send = 1)
    {
        using var s = new AudioSource { Position = new(0, 1.5f, 0), Reverb = send };
        Render(2.5f);  // the previous echo is gone, the current room is simulated
        s.Play(click);
        float[] x = Render(2.5f);
        const int step = Rate / 50;
        var level = new List<float>();
        for (int i = 0; i + step * 2 <= x.Length; i += step * 2)
        {
            float e = 0;
            for (int k = i; k < i + step * 2; k++) e += x[k] * x[k];
            level.Add(e);
        }
        int end = (int)(click.Length * 50) + 3;
        float tail = level.Skip(end).Sum(), total = level.Sum();
        int quiet = level.FindIndex(end, e => e < level[end] / 100);
        return (Db(MathF.Sqrt(tail / total)), quiet < 0 ? 9 : (quiet - end) / 50f, MathF.Sqrt(total));
    }

    static void Echo(string sounds)
    {
        var clip = new AudioClip(Path.Combine(sounds, "roar.wav"));
        float wood = WallLoss(clip, AudioMaterial.Wood), concrete = WallLoss(clip, AudioMaterial.Concrete), glass = WallLoss(clip, AudioMaterial.Glass);
        Check("стена из дерева, дБ", wood > 5, wood);
        Check("стена из стекла, дБ", glass > 5, glass);
        Check("бетон глушит сильнее дерева, дБ", concrete > wood, concrete);

        var click = new AudioClip(Path.Combine(sounds, "click.wav"));
        var dry = Tail(click);
        Audio.SetReverb(true);
        var nowhere = Tail(click);
        var ground = Room(50, 3, closed: false);
        var field = Tail(click);
        ground.ForEach(p => p.Dispose());
        var small = Room(2, 3);
        var inSmall = Tail(click);
        var noSend = Tail(click, 0);
        foreach (ReverbQuality q in Enum.GetValues<ReverbQuality>())
        {
            Audio.SetReverb(true, 1, q);
            var t = Tail(click);
            Console.WriteLine($"       комната 4 м, {q}: хвост {t.Tail:F1} дБ, спад 20 дБ за {t.Decay:F2} с, расчёт {Audio.ReverbMilliseconds:F1} мс");
            // Sabine: 0.161 * 48 m3 / (80 m2 * 0.07) = 1.4 s for 60 dB, 0.46 s for 20 dB.
            if (q == ReverbQuality.Medium) Check("комната 4 м гудит как по формуле (0,46 с на 20 дБ), с", t.Decay is > 0.25f and < 0.7f, t.Decay);
        }
        Audio.SetReverb(true);
        small.ForEach(p => p.Dispose());
        var large = Room(12, 8);
        var inLarge = Tail(click);
        Console.WriteLine($"       хвост дБ: сухо {dry.Tail:F1}, пустота {nowhere.Tail:F1}, поле {field.Tail:F1}, комната 4 м {inSmall.Tail:F1}, зал 24 м {inLarge.Tail:F1}");
        Console.WriteLine($"       общая громкость к сухой, дБ: поле {Db(field.Total / dry.Total):F1}, комната {Db(inSmall.Total / dry.Total):F1}, зал {Db(inLarge.Total / dry.Total):F1}");
        Check("в пустоте эха нет, дБ", nowhere.Tail < -80, nowhere.Tail);
        Check("в комнате эхо сильнее, чем в поле, дБ", inSmall.Tail - field.Tail > 10, inSmall.Tail - field.Tail);
        Check("зал гудит дольше комнаты, спад 20 дБ, с", inLarge.Decay > inSmall.Decay, inLarge.Decay);
        Check("Reverb = 0: эха нет, дБ", noSend.Tail < -80, noSend.Tail);
        Seams("щелчки с эхом");
        foreach (ReverbQuality q in Enum.GetValues<ReverbQuality>())
        {
            Audio.SetReverb(true, 1, q);
            Render(0.3f);
            Check($"расчёт эха, качество {q}, мс", Audio.ReverbMilliseconds < 1000, Audio.ReverbMilliseconds);
        }
        var block = new float[Frame * 2];
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 300; i++) Audio.Render(block);
        float mix = (float)clock.Elapsed.TotalMilliseconds / 300;
        Check("эхо High: микс, мс из 10,7", mix < 3, mix);
        large.ForEach(p => p.Dispose());
        Audio.SetReverb(false);
        Render(0.2f);
    }

    // Two rooms with a doorway in the far left corner, standing on open ground.
    static List<AudioMesh> TwoRooms()
    {
        const float f = -1.5f, c = 1.5f;
        const AudioMaterial m = AudioMaterial.Wood;
        return
        [
            AudioMesh.Box(new(-30, -30, f - 0.2f), new(30, 30, f), AudioMaterial.Ground),
            AudioMesh.Box(new(-6, -4, c), new(6, 4, c + 0.2f), m),
            AudioMesh.Box(new(-6, 3.8f, f), new(6, 4, c), m), AudioMesh.Box(new(-6, -4, f), new(6, -3.8f, c), m),
            AudioMesh.Box(new(-6, -3.8f, f), new(-5.8f, 3.8f, c), m), AudioMesh.Box(new(5.8f, -3.8f, f), new(6, 3.8f, c), m),
            AudioMesh.Box(new(0, -3.8f, f), new(0.2f, 2.4f, c), m), AudioMesh.Box(new(0, 3.4f, f), new(0.2f, 3.8f, c), m),
            AudioMesh.Box(new(0, 2.4f, 0.6f), new(0.2f, 3.4f, c), m),
        ];
    }

    static AudioMesh Door() => AudioMesh.Box(new(0.05f, 2.4f, -1.5f), new(0.15f, 3.4f, 0.6f), AudioMaterial.Wood, movable: true);

    static AudioPathVolume TwoRoomsVolume(float angle = 0)
    {
        Vector3 x = new(MathF.Cos(angle), MathF.Sin(angle), 0), y = new(-x.Y, x.X, 0);
        return new AudioPathVolume(new(0, 0, -0.1f), x * 14, y * 10, new(0, 0, 3.1f), 1);
    }

    // How much louder a sound becomes when only MinDistance changes.
    static void MinDistances(AudioClip clip)
    {
        float Total(float distance, float min)
        {
            using var s = new AudioSource { Position = new(0, distance, 0), MinDistance = min };
            s.Play(clip);
            float total = Rms(Render(1.5f));
            s.Dispose();
            Render(0.05f);
            return total;
        }
        float one = Total(20, 1);
        float near = Db(Total(20, 5) / one), full = Db(Total(20, 40) / one);
        Check("громкость: полная до 5 м, слышно с 20 м, дБ", MathF.Abs(near - Db(5)) < 0.2f, near);
        Check("громкость: полная до 40 м, слышно с 20 м, дБ", MathF.Abs(full - Db(20)) < 0.2f, full);
    }

    // A sound outside the boxes must not get the way of another one.
    static void ForeignPaths(AudioClip clip)
    {
        using var volume = TwoRoomsVolume();
        using var before = new AudioSource { Position = new(50, 20, 0) };
        using var inside = new AudioSource { Position = new(3, -3, 0) };
        using var after = new AudioSource { Position = new(60, -30, 5) };
        using var above = new AudioSource { Position = new(3, -3, 40) };
        AudioSource[] all = [before, inside, after, above];
        foreach (var s in all) s.Play(clip, true);
        Render(0.5f);
        float way = inside.PathLoudness;
        Check("обход: звук в доме нашёл путь", way > 0.05f, way);
        float Strangers() => MathF.Max(MathF.Max(before.PathLoudness, after.PathLoudness), above.PathLoudness);
        Check("обход: звуки вне зоны не берут чужой путь", Strangers() == 0, Strangers());
        // Silent sounds are searched for last, so the order changes.
        inside.Stop();
        Render(0.5f);
        Check("обход: и когда звук в доме замолчал", Strangers() == 0, Strangers());
        before.Stop();
        after.Stop();
        Render(0.5f);
        Check("обход: и когда замолчали другие", Strangers() == 0, Strangers());
        foreach (var s in all) s.Play(clip, true);

        inside.MinDistance = 3;
        Render(0.5f);
        Check("обход: полная громкость до 3 м, раз", MathF.Abs(inside.PathLoudness / way - 3) < 0.1f, inside.PathLoudness / way);
        inside.MinDistance = 1;

        Audio.SetListener(new(40, 40, 0), Vector3.UnitX, Vector3.UnitZ);
        Render(0.5f);
        Check("обход: слушатель вне зоны", all.All(s => s.PathLoudness == 0), all.Max(s => s.PathLoudness));
        Audio.SetListener(new(-3, -3, 0), Vector3.UnitX, Vector3.UnitZ);
        Render(0.5f);
        Check("обход: слушатель вернулся", MathF.Abs(inside.PathLoudness / way - 1) < 0.05f, inside.PathLoudness / way);
    }

    static void Paths(AudioClip clip)
    {
        Vector3 ear = new(-3, -3, 0), other = new(3, -3, 0);
        Audio.SetListener(ear, Vector3.UnitX, Vector3.UnitZ);
        var house = TwoRooms();
        var door = Door();
        var wall = Measure(clip, other);
        var near = Measure(clip, new(-3, 0, 0));
        Audio.SetPaths(true);
        var none = Measure(clip, other);
        Check("обход без зоны ничего не меняет", Difference(wall.Data, none.Data) < 1e-5f, Difference(wall.Data, none.Data));

        // Baked with the door closed, on purpose.
        var volume = TwoRoomsVolume();
        Render(0.2f);
        var probes = AudioPathVolume.Probes;
        Check("обход: точки в 1,5 м над полом и внутри зоны",
            probes.Length > 100 && probes.All(p => MathF.Abs(p.X) < 7.1f && MathF.Abs(p.Y) < 5.1f && MathF.Abs(p.Z) < 0.1f), probes.Length);
        Console.WriteLine($"       расчёт путей между точками: {AudioPathVolume.BakeMilliseconds:F1} мс");
        var closed = Measure(clip, other);
        Check("обход: дверь закрыта, только сквозь стену, дБ", MathF.Abs(Db(closed.Total / wall.Total)) < 0.5f, Db(closed.Total / wall.Total));
        door.Dispose();
        Render(0.2f);
        var open = Measure(clip, other);
        Check("обход: дверь открыта, громче, дБ", Db(open.Total / wall.Total) is > 5 and < 15, Db(open.Total / wall.Total));
        Check("обход: но тише, чем рядом, дБ", Db(near.Total / open.Total) > 10, Db(near.Total / open.Total));
        Check("обход: слышно слева, где проём, дБ", Db(open.L / open.R) > 5, Db(open.L / open.R));
        var visible = Measure(clip, new(-3, 0, 0));
        Check("обход: звук на виду не удваивается, дБ", MathF.Abs(Db(visible.Total / near.Total)) < 0.1f, Db(visible.Total / near.Total));

        Audio.SetListener(ear, -Vector3.UnitX, Vector3.UnitZ);
        var turned = Measure(clip, other);
        Check("обход: отвернулись, проём справа, дБ", Db(turned.R / turned.L) > 5, Db(turned.R / turned.L));
        Audio.SetListener(ear, Vector3.UnitX, Vector3.UnitZ);

        door = Door();
        Render(0.2f);
        var again = Measure(clip, other);
        Check("обход: дверь закрыли снова, дБ", MathF.Abs(Db(again.Total / wall.Total)) < 0.5f, Db(again.Total / wall.Total));
        door.Dispose();
        using (var lasting = new AudioSource { Position = other })
        {
            lasting.Play(clip, true);
            Render(0.3f);
            float before = lasting.PathLoudness;
            volume.Dispose();
            Render(0.3f);
            Check("обход: зону убрали посреди звука", before > 0 && lasting.PathLoudness == 0, lasting.PathLoudness);
        }
        Render(0.2f);
        var gone = Measure(clip, other);
        Check("обход: зону убрали, дБ", MathF.Abs(Db(gone.Total / wall.Total)) < 0.5f, Db(gone.Total / wall.Total));
        volume = TwoRoomsVolume(0.5f);
        Render(0.2f);
        float far = AudioPathVolume.Probes.Max(p => MathF.Abs(Vector3.Dot(p, new(-MathF.Sin(0.5f), MathF.Cos(0.5f), 0))));
        Check("обход: повёрнутая зона", far is > 4 and < 5.1f, far);
        volume.Dispose();
        using (TwoRoomsVolume()) Walk();
        Audio.SetListener(ear, Vector3.UnitX, Vector3.UnitZ);
        ForeignPaths(clip);
        PathLoad(clip);
        Audio.SetPaths(false);
        house.ForEach(p => p.Dispose());
        Audio.SetListener(Vector3.Zero, Vector3.UnitY, Vector3.UnitZ);
    }

    // From one room through the doorway into the other while the door slams: no clicks.
    static void Walk()
    {
        string path = Path.Combine(Path.GetTempPath(), $"rake_walk_{Environment.ProcessId}.wav");
        WriteTone(path, 200, 1.0f);
        var tone = new AudioClip(path);
        File.Delete(path);
        using var s = new AudioSource { Position = new(3, -3, 0), MinDistance = 3 };
        s.Play(tone, true);
        AudioMesh? door = null;
        var block = new float[Frame * 2];
        float previousL = 0, previousR = 0, jump = 0, peak = 0, loudest = 0;
        Vector3 a = new(-3, -3, 0), b = new(-1, 2.9f, 0), c = new(1.5f, 2.9f, 0), d = new(2, 0, 0);
        for (int i = 0; i < 1000; i++)
        {
            float t = i / 1000f;
            var at = t < 0.5f ? Vector3.Lerp(a, b, t * 2) : t < 0.75f ? Vector3.Lerp(b, c, t * 4 - 2) : Vector3.Lerp(c, d, t * 4 - 3);
            Audio.SetListener(at, Vector3.UnitX, Vector3.UnitZ);
            if (i is 150 or 300) door = Door();
            if (i is 220 or 370) door!.Dispose();
            Audio.Update();
            Audio.Render(block);
            loudest = MathF.Max(loudest, s.PathLoudness);
            for (int k = 0; k < block.Length; k += 2)
            {
                if (i > 1) jump = MathF.Max(jump, MathF.Max(MathF.Abs(block[k] - previousL), MathF.Abs(block[k + 1] - previousR)));
                previousL = block[k]; previousR = block[k + 1];
                peak = MathF.Max(peak, MathF.Max(MathF.Abs(previousL), MathF.Abs(previousR)));
            }
        }
        float ratio = jump / (peak * 2 * MathF.PI * 200 / Rate);
        Check("обход: проход через проём и дверь без щелчков, скачок к норме", ratio < 1.3f && loudest > 0.05f, ratio);
    }

    static void PathLoad(AudioClip clip)
    {
        using var volume = TwoRoomsVolume();
        var all = Enumerable.Range(0, 32).Select(i => new AudioSource { Position = new(1 + i % 4, -3 + i / 4 * 0.6f, 0), Volume = 0.05f }).ToList();
        all.ForEach(s => s.Play(clip, true));
        Render(0.3f);
        Check("обход: считается для 16 ближайших", all.Count(s => s.PathLoudness > 0) is > 8 and <= 16, all.Count(s => s.PathLoudness > 0));
        var block = new float[Frame * 2];
        var mix = new Stopwatch();
        for (int i = 0; i < 300; i++) { Audio.Update(); mix.Start(); Audio.Render(block); mix.Stop(); }
        double used = mix.Elapsed.TotalMilliseconds / 300, budget = 1000.0 * Frame / Rate;
        Check($"обход: 32 звука, микс, мс из {budget:F1}", used < budget / 2, (float)used);
        all.ForEach(s => s.Dispose());
        Render(0.1f);
    }

    static void ThreadedPaths(string sounds)
    {
        try { Audio.Init(Rate, Frame); }
        catch (AudioException) { return; }
        Audio.MasterVolume = 0;
        Audio.SetReverb(true, 1, ReverbQuality.Medium);
        Audio.SetPaths(true);
        Audio.SetListener(new(-3, -3, 0), Vector3.UnitX, Vector3.UnitZ);
        var clip = new AudioClip(Path.Combine(sounds, "roar.wav"));
        var house = TwoRooms();
        var volume = TwoRoomsVolume();
        using var s = new AudioSource { Position = new(3, -3, 0) };
        s.Play(clip, loop: true);
        Audio.Update();
        var clock = Stopwatch.StartNew();
        double worst = 0, delay = 0, changed = 0;
        int changes = 0, bakes = 0;
        AudioMesh? door = null;
        bool waiting = false, bad = false;
        while (clock.Elapsed.TotalSeconds < (waiting ? 10 : 6))
        {
            double now = clock.Elapsed.TotalMilliseconds;
            if (!waiting && now - changed > 60 + changes * 7 % 60)
            {
                if (door is null) door = Door(); else { door.Dispose(); door = null; }
                changed = now; waiting = true; changes++;
                if (changes % 10 == 0) { volume.Dispose(); volume = TwoRoomsVolume(); bakes++; }
            }
            using (var extra = new AudioSource { Position = new(2, 0, 0) }) { extra.Play(clip); }
            double start = clock.Elapsed.TotalMilliseconds;
            Audio.Update();
            worst = Math.Max(worst, clock.Elapsed.TotalMilliseconds - start);
            bad |= !float.IsFinite(s.PathLoudness);
            if (waiting && s.PathLoudness > 0 == door is null) { waiting = false; delay = Math.Max(delay, now - changed); }
            else if (waiting && now - changed > 2000) break;
            Thread.Sleep(8);
        }
        Check("потоки: дверь и обход, раз", changes > 15 && bakes > 0 && !waiting && !bad, changes);
        Check("потоки: дверь слышно не позже, мс", delay < 600, (float)delay);
        Check("потоки: худший Update вместе с расчётом путей, мс", worst < 50, (float)worst);
        house.ForEach(p => p.Dispose());
        Audio.Shutdown();
    }

    // The real audio device and the real simulation thread, muted, with geometry changing all the time.
    static void Threaded(string sounds)
    {
        try { Audio.Init(Rate, Frame); }
        catch (AudioException e) { Console.WriteLine($"ПРОПУСК многопоточная проверка: {e.Message}"); return; }
        Audio.MasterVolume = 0;
        Audio.SetReverb(true, 1, ReverbQuality.High);
        var clip = new AudioClip(Path.Combine(sounds, "roar.wav"));
        var room = Room(5, 3);
        using var s = new AudioSource { Position = new(0, 3, 0) };
        s.Play(clip, loop: true);
        var clock = Stopwatch.StartNew();
        double worst = 0, delay = 0, simulation = 0;
        int changes = 0;
        AudioMesh? wall = null;
        double changed = 0;
        bool waiting = false;
        while (clock.Elapsed.TotalSeconds < (waiting ? 10 : 6))
        {
            double now = clock.Elapsed.TotalMilliseconds;
            if (!waiting && now - changed > 40 + changes * 7 % 60)  // out of step with the simulation
            {
                if (wall is null) wall = AudioMesh.Box(new(-3, 1.4f, -1), new(3, 1.6f, 1));
                else { wall.Dispose(); wall = null; }
                changed = now;
                waiting = true;
                changes++;
            }
            using (var extra = new AudioSource()) { extra.Play(clip); }
            Audio.Update();
            worst = Math.Max(worst, clock.Elapsed.TotalMilliseconds - now);
            if (waiting && (s.Visibility < 0.5f) == (wall is not null)) { waiting = false; delay = Math.Max(delay, now - changed); }
            simulation = Math.Max(simulation, Audio.ReverbMilliseconds);
            Thread.Sleep(8);
        }
        Check("потоки: геометрия менялась, раз", changes > 20 && !waiting, changes);
        Check("потоки: стена учтена не позже, мс", delay < 500, (float)delay);
        Check("потоки: худший Update, мс", worst < 8, (float)worst);
        Console.WriteLine($"       расчёт эха в потоке, худший: {simulation:F0} мс");
        room.ForEach(p => p.Dispose());
        Audio.Shutdown();
    }

    static void AllClips(string sounds)
    {
        var bad = new List<string>();
        string[] files = Directory.GetFiles(sounds);
        foreach (string file in files)
        {
            try { _ = new AudioClip(file); }
            catch (AudioException e) { bad.Add($"{Path.GetFileName(file)}: {e.Message}"); }
        }
        Check($"загрузились все звуки из папки, из {files.Length}", bad.Count == 0, files.Length - bad.Count);
        bad.ForEach(b => Console.WriteLine("      " + b));
    }

    static void Load(AudioClip clip)
    {
        using var wall = AudioMesh.Box(new(-5, 1.4f, -5), new(5, 1.6f, 5));
        var all = Enumerable.Range(0, 64).Select(_ => new AudioSource { Volume = 0.05f }).ToList();
        for (int i = 0; i < all.Count; i++)
        {
            all[i].Position = new(i % 8 - 4, i / 8 + 1, 0);
            all[i].Play(clip, loop: true);
        }
        Audio.Update();
        var block = new float[Frame * 2];
        var update = new Stopwatch();
        var mix = new Stopwatch();
        const int blocks = 500;
        for (int i = 0; i < blocks; i++)
        {
            update.Start(); Audio.Update(); update.Stop();
            mix.Start(); Audio.Render(block); mix.Stop();
        }
        double budget = 1000.0 * Frame / Rate, used = mix.Elapsed.TotalMilliseconds / blocks;
        Check($"64 источника: микс, мс из {budget:F1}", used < budget / 2, (float)used);
        Check("64 источника: Update, мс", update.Elapsed.TotalMilliseconds / blocks < 2, (float)(update.Elapsed.TotalMilliseconds / blocks));
        all.ForEach(s => s.Dispose());
        Render(0.1f);
        for (int round = 0; round < 5; round++)
        {
            all = Enumerable.Range(0, 128).Select(_ => new AudioSource()).ToList();
            all.ForEach(s => s.Dispose());
            Render(0.05f);
        }
        Check("128 источников создаются и освобождаются 5 раз", true, 5);
    }

    static void Reinit()
    {
        for (int i = 0; i < 3; i++)
        {
            Audio.Init(Rate, Frame, useDevice: false);
            Audio.Update();
            Audio.Shutdown();
        }
        Check("повторный Init/Shutdown", true, 3);
    }

    record struct Result(float L, float R, float[] Data, float Visibility)
    {
        public readonly float Total => MathF.Sqrt(L * L + R * R);
    }

    static Result Measure(AudioClip clip, Vector3 position)
    {
        using var s = new AudioSource();
        s.Position = position;
        s.Play(clip);
        float[] data = Render(1.5f);
        float l = 0, r = 0;
        for (int i = 0; i < data.Length; i += 2) { l += data[i] * data[i]; r += data[i + 1] * data[i + 1]; }
        var result = new Result(MathF.Sqrt(l), MathF.Sqrt(r), data, s.Visibility);
        s.Dispose();
        Render(0.05f);
        return result;
    }

    static float[] Render(float seconds)
    {
        int blocks = (int)MathF.Ceiling(seconds * Rate / Frame);
        var data = new float[blocks * Frame * 2];
        for (int i = 0; i < blocks; i++)
        {
            Audio.Update();
            Audio.Render(data.AsSpan(i * Frame * 2, Frame * 2));
        }
        return data;
    }

    static float Rms(float[] x) => MathF.Sqrt(x.Sum(v => v * v) / x.Length);
    static float Db(float ratio) => 20 * MathF.Log10(ratio);
    static float Difference(float[] a, float[] b) => Rms(a.Zip(b, (x, y) => x - y).ToArray()) / Rms(a);

    static void WriteTone(string path, float hz, float seconds)
    {
        int n = (int)(Rate * seconds);
        using var w = new BinaryWriter(File.Create(path));
        w.Write("RIFF"u8); w.Write(36 + n * 2); w.Write("WAVEfmt "u8);
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(n * 2);
        for (int i = 0; i < n; i++) w.Write((short)(16000 * MathF.Sin(2 * MathF.PI * hz * i / Rate)));
    }

    static void Check(string name, bool ok, float value)
    {
        if (!ok) failures++;
        Console.WriteLine($"{(ok ? "ОК    " : "ОШИБКА")} {name}: {value:F3}");
    }
}
