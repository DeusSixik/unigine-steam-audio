using System.Diagnostics;
using System.Numerics;
using System.Text;
using RakeAudio;

Console.OutputEncoding = Encoding.UTF8;

string sounds = Samples.Create();
string? extra = args.FirstOrDefault(a => !a.StartsWith("--"));
if (args.FirstOrDefault(a => a.StartsWith("--selftest")) is { } test)
    return SelfTest.Run(sounds, test.Split(':').ElementAtOrDefault(1), extra);

Audio.Init();
try
{
    Audio.SetListener(Vector3.Zero, Vector3.UnitY, Vector3.UnitZ);
    var roar = new AudioClip(Path.Combine(sounds, "roar.wav"));
    var steps = new AudioClip(Path.Combine(sounds, "steps.wav"));
    var wind = new AudioClip(Path.Combine(sounds, "wind.wav"), spatial: false);

    using var beast = new AudioSource { MinDistance = 3 };
    using var feet = new AudioSource { MinDistance = 2, Volume = 0.8f };
    using var ambience = new AudioSource { Volume = 0.25f };
    ambience.Play(wind, loop: true);
    feet.Play(steps, loop: true);

    Console.WriteLine("Наденьте наушники. Любая клавиша: дальше.\n");

    Console.WriteLine("1. Зверь бегает вокруг вас по кругу.");
    Loop(t => Circle(t, 4), t => $"{Side(Circle(t, 4))}");

    Console.WriteLine("\n2. Зверь ходит впереди влево-вправо, посередине бетонная стена.");
    using (AudioMesh.Box(new(-2, 3, -2), new(2, 3.3f, 4), AudioMaterial.Concrete))
        Loop(t => new(6 * MathF.Sin(t * 0.7f), 6, 0), _ => beast.Visibility < 0.5f ? "за стеной " : "на виду   ");

    void Loop(Func<float, Vector3> path, Func<float, string> status)
    {
        var clock = Stopwatch.StartNew();
        float nextRoar = 0;
        while (Console.IsInputRedirected ? clock.Elapsed.TotalSeconds < 5 : !Console.KeyAvailable)
        {
            float t = (float)clock.Elapsed.TotalSeconds;
            beast.Position = feet.Position = path(t);
            if (t >= nextRoar)
            {
                beast.Play(roar);
                nextRoar = t + roar.Length + 0.7f;
            }
            Audio.Update();
            Console.Write($"\r   {status(t),-20}");
            Thread.Sleep(16);
        }
        if (!Console.IsInputRedirected) Console.ReadKey(true);
    }
}
finally
{
    Audio.Shutdown();
}
return 0;

static Vector3 Circle(float t, float radius) => new(radius * MathF.Sin(t), radius * MathF.Cos(t), 0);

static string Side(Vector3 p) => MathF.Abs(p.X) > MathF.Abs(p.Y)
    ? p.X > 0 ? "справа" : "слева"
    : p.Y > 0 ? "спереди" : "сзади";
