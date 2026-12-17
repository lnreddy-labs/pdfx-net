using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using PdfX.Tests.Fixtures;

namespace PdfX.Fuzz;

public sealed record MutationConfig(
    string Target,
    long MaxIterations,
    double DurationSeconds,
    string SeedsDir,
    string CrashesDir,
    int Seed);

public sealed record CrashSummary(
    string Signature,
    string Target,
    string ExceptionType,
    string Message,
    string TopFrame,
    string ReproPath,
    int Count);

public static class MutationRunner
{
    private static readonly byte[][] PdfTokens =
    [
        "xref\n"u8.ToArray(),
        "trailer\n<< /Size 1 /Root 1 0 R >>\n"u8.ToArray(),
        "startxref\n0\n%%EOF\n"u8.ToArray(),
        "/ObjStm "u8.ToArray(),
        "/XRef "u8.ToArray(),
        "/W [1 2 1] "u8.ToArray(),
        "/Index [0 10] "u8.ToArray(),
        "/Prev 0 "u8.ToArray(),
        "/XRefStm 0 "u8.ToArray(),
        "/Filter /FlateDecode "u8.ToArray(),
        "/DecodeParms << /Predictor 12 /Columns 4 >> "u8.ToArray(),
        "stream\n"u8.ToArray(),
        "\nendstream\n"u8.ToArray(),
        "1 0 obj\n"u8.ToArray(),
        "\nendobj\n"u8.ToArray(),
        "<< "u8.ToArray(),
        " >>"u8.ToArray(),
        "["u8.ToArray(),
        "]"u8.ToArray(),
        "BT /F1 12 Tf 72 720 Td (secret 123-45-6789) Tj ET\n"u8.ToArray(),
        "q 0 0 0 rg 70 716 120 18 re f Q\n"u8.ToArray(),
        "[(A) -100 (B)] TJ\n"u8.ToArray(),
        "<00010002>"u8.ToArray(),
        " 9999999999 "u8.ToArray(),
        " -1 "u8.ToArray()
    ];

    private static readonly byte[] InterestingBytes = [0x00, 0x01, 0x0A, 0x0D, 0x20, 0x25, 0x28, 0x29, 0x2F, 0x3C, 0x3E, 0x5B, 0x5C, 0x5D, 0x7F, 0x80, 0xFF];

    public static int Run(MutationConfig config)
    {
        var corpus = LoadSeeds(config.SeedsDir);
        if (corpus.Count == 0)
        {
            Console.Error.WriteLine("No seed inputs available.");
            return 2;
        }

        Directory.CreateDirectory(config.CrashesDir);

        string[] targets = config.Target.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? FuzzTargets.AllTargetNames
            : [config.Target.ToLowerInvariant()];

        var rng = new Random(config.Seed);
        var crashes = new Dictionary<string, CrashSummary>(StringComparer.Ordinal);
        long iterations = 0;
        long gracefulRejections = 0;
        long totalCrashes = 0;

        var sw = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;
        double maxSeconds = config.DurationSeconds > 0 ? config.DurationSeconds : double.MaxValue;
        long maxIters = config.MaxIterations > 0 ? config.MaxIterations : long.MaxValue;

        string? activeTarget = null;
        byte[]? activeInput = null;
        long activeIter = 0;
        long activeStartTicks = 0;
        bool done = false;

        var watchdog = new Thread(() =>
        {
            while (!Volatile.Read(ref done))
            {
                Thread.Sleep(500);
                long startTicks = Volatile.Read(ref activeStartTicks);
                if (startTicks == 0) continue;
                double elapsedSec = (Stopwatch.GetTimestamp() - startTicks) / (double)Stopwatch.Frequency;
                if (elapsedSec >= 3.0)
                {
                    string t = activeTarget ?? "unknown";
                    byte[] inp = activeInput ?? [];
                    string hash = Convert.ToHexString(SHA256.HashData(inp))[..10].ToLowerInvariant();
                    string binPath = Path.Combine(config.CrashesDir, $"hang_{t}_{hash}.bin");
                    string txtPath = Path.Combine(config.CrashesDir, $"hang_{t}_{hash}.txt");
                    File.WriteAllBytes(binPath, inp);
                    File.WriteAllText(txtPath,
                        $"Target: {t}\n" +
                        $"Issue: HANG / INFINITE LOOP (> {elapsedSec:0.0}s on iteration {Volatile.Read(ref activeIter)})\n" +
                        $"InputBytes: {inp.Length}\n");
                    Console.Error.WriteLine($"[PdfX.Fuzz] HANG DETECTED on target '{t}' (iter {Volatile.Read(ref activeIter)}, {elapsedSec:0.0}s). Saved reproducer to '{binPath}'.");
                    Environment.Exit(1);
                }
            }
        })
        {
            IsBackground = true,
            Name = "PdfX.Fuzz.Watchdog"
        };
        watchdog.Start();

        Console.WriteLine($"[PdfX.Fuzz] Starting in-process mutation fuzzer: targets=[{string.Join(", ", targets)}], seeds={corpus.Count}, maxDuration={config.DurationSeconds:0.#}s, maxIters={(maxIters == long.MaxValue ? "unlimited" : maxIters.ToString())}, rngSeed={config.Seed}");

        try
        {
            while (iterations < maxIters && sw.Elapsed.TotalSeconds < maxSeconds)
            {
                string target = targets[iterations % targets.Length];
                byte[] baseSeed = corpus[rng.Next(corpus.Count)];
                byte[] mutated = Mutate(baseSeed, corpus, rng);

                iterations++;
                activeTarget = target;
                activeInput = mutated;
                Volatile.Write(ref activeIter, iterations);
                Volatile.Write(ref activeStartTicks, Stopwatch.GetTimestamp());

                try
                {
                    FuzzTargets.RunTarget(target, mutated, swallowGraceful: false);
                }
                catch (Exception ex) when (FuzzTargets.IsGracefulRejection(ex))
                {
                    gracefulRejections++;
                }
                catch (Exception ex)
                {
                    totalCrashes++;
                    RecordCrash(crashes, config.CrashesDir, target, mutated, ex);
                }
                finally
                {
                    Volatile.Write(ref activeStartTicks, 0);
                }

                if (sw.Elapsed - lastReport >= TimeSpan.FromSeconds(5))
                {
                    lastReport = sw.Elapsed;
                    double eps = iterations / Math.Max(0.001, sw.Elapsed.TotalSeconds);
                    Console.WriteLine($"[PdfX.Fuzz] t={sw.Elapsed.TotalSeconds:0.0}s iters={iterations:N0} ({eps:N0}/s) graceful={gracefulRejections:N0} crashes={totalCrashes:N0} uniqueClasses={crashes.Count}");
                }
            }
        }
        finally
        {
            Volatile.Write(ref done, true);
        }

        sw.Stop();
        double finalEps = iterations / Math.Max(0.001, sw.Elapsed.TotalSeconds);
        Console.WriteLine();
        Console.WriteLine($"[PdfX.Fuzz] DONE in {sw.Elapsed.TotalSeconds:0.0}s | iterations={iterations:N0} ({finalEps:N0}/s) | graceful={gracefulRejections:N0} | totalCrashes={totalCrashes:N0} | uniqueCrashClasses={crashes.Count}");

        foreach (var c in crashes.Values.OrderByDescending(x => x.Count))
        {
            Console.WriteLine($"  - [{c.Target}] {c.ExceptionType} (x{c.Count}) at {c.TopFrame}");
            Console.WriteLine($"    Message: {c.Message}");
            Console.WriteLine($"    Repro:   {c.ReproPath}");
        }

        return crashes.Count > 0 ? 1 : 0;
    }

    private static List<byte[]> LoadSeeds(string seedsDir)
    {
        var list = new List<byte[]>();
        if (Directory.Exists(seedsDir))
        {
            foreach (string file in Directory.EnumerateFiles(seedsDir, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    byte[] bytes = File.ReadAllBytes(file);
                    if (bytes.Length > 0 && bytes.Length <= 512 * 1024)
                        list.Add(bytes);
                }
                catch
                {
                }
            }
        }

        if (list.Count == 0)
        {
            foreach (var sample in RealWorldPdfFactory.CreateAll())
                list.Add(sample.Bytes);
            list.Add("BT /F1 12 Tf 72 720 Td (Secret SSN: 123-45-6789) Tj ET\nq 0 0 0 rg 70 716 180 16 re f Q\n"u8.ToArray());
            list.Add("\x00\x78\x9c\x4b\x4c\x4a\x06\x00\x02\x48\x01\x27"u8.ToArray());
        }

        return list;
    }

    private static byte[] Mutate(byte[] input, List<byte[]> corpus, Random rng)
    {
        // Cap mutated buffer size to avoid OOM in random splicing
        const int maxLen = 64 * 1024;
        var buf = new List<byte>(Math.Min(input.Length + 64, maxLen));
        buf.AddRange(input.Length > maxLen ? input[..maxLen] : input);

        int mutations = 1 + rng.Next(4);
        for (int m = 0; m < mutations; m++)
        {
            int op = rng.Next(9);
            switch (op)
            {
                case 0: // Bit flip
                    if (buf.Count > 0)
                    {
                        int idx = rng.Next(buf.Count);
                        buf[idx] ^= (byte)(1 << rng.Next(8));
                    }
                    break;
                case 1: // Random byte overwrite
                    if (buf.Count > 0)
                        buf[rng.Next(buf.Count)] = (byte)rng.Next(256);
                    break;
                case 2: // Interesting byte substitution
                    if (buf.Count > 0)
                        buf[rng.Next(buf.Count)] = InterestingBytes[rng.Next(InterestingBytes.Length)];
                    break;
                case 3: // Delete slice
                    if (buf.Count > 4)
                    {
                        int pos = rng.Next(buf.Count);
                        int len = Math.Min(buf.Count - pos, 1 + rng.Next(Math.Min(64, buf.Count)));
                        buf.RemoveRange(pos, len);
                    }
                    break;
                case 4: // Insert PDF token
                    if (buf.Count < maxLen - 64)
                    {
                        byte[] token = PdfTokens[rng.Next(PdfTokens.Length)];
                        int pos = rng.Next(buf.Count + 1);
                        buf.InsertRange(pos, token);
                    }
                    break;
                case 5: // Truncate
                    if (buf.Count > 2)
                    {
                        int newLen = rng.Next(1, buf.Count);
                        buf.RemoveRange(newLen, buf.Count - newLen);
                    }
                    break;
                case 6: // Duplicate chunk
                    if (buf.Count > 4 && buf.Count < maxLen - 128)
                    {
                        int src = rng.Next(buf.Count);
                        int len = Math.Min(buf.Count - src, 1 + rng.Next(32));
                        var chunk = buf.GetRange(src, len);
                        buf.InsertRange(rng.Next(buf.Count + 1), chunk);
                    }
                    break;
                case 7: // Splice with another seed
                    if (corpus.Count > 1 && buf.Count > 4)
                    {
                        byte[] other = corpus[rng.Next(corpus.Count)];
                        if (other.Length > 4)
                        {
                            int cutA = rng.Next(buf.Count);
                            int cutB = rng.Next(other.Length);
                            int take = Math.Min(other.Length - cutB, Math.Max(1, maxLen - cutA));
                            buf.RemoveRange(cutA, buf.Count - cutA);
                            for (int i = 0; i < take; i++) buf.Add(other[cutB + i]);
                        }
                    }
                    break;
                case 8: // Overwrite 4-byte integer with extreme value
                    if (buf.Count >= 4)
                    {
                        int pos = rng.Next(buf.Count - 3);
                        uint val = rng.Next(4) switch
                        {
                            0 => 0u,
                            1 => 0xFFFFFFFFu,
                            2 => 0x7FFFFFFFu,
                            _ => 0x80000000u
                        };
                        buf[pos] = (byte)(val >> 24);
                        buf[pos + 1] = (byte)(val >> 16);
                        buf[pos + 2] = (byte)(val >> 8);
                        buf[pos + 3] = (byte)val;
                    }
                    break;
            }
        }

        return buf.ToArray();
    }

    private static void RecordCrash(
        Dictionary<string, CrashSummary> crashes,
        string crashesDir,
        string target,
        byte[] input,
        Exception ex)
    {
        string topFrame = ExtractTopPdfXFrame(ex);
        string exType = ex.GetType().FullName ?? ex.GetType().Name;
        string sig = $"{target}|{exType}|{topFrame}";

        if (crashes.TryGetValue(sig, out var existing))
        {
            crashes[sig] = existing with { Count = existing.Count + 1 };
            return;
        }

        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sig)))[..10].ToLowerInvariant();
        string safeEx = ex.GetType().Name;
        string binName = $"{target}_{safeEx}_{hash}.bin";
        string binPath = Path.Combine(crashesDir, binName);
        string txtPath = Path.Combine(crashesDir, $"{target}_{safeEx}_{hash}.txt");

        File.WriteAllBytes(binPath, input);
        File.WriteAllText(txtPath,
            $"Target: {target}\n" +
            $"Exception: {exType}\n" +
            $"Message: {ex.Message}\n" +
            $"TopFrame: {topFrame}\n" +
            $"InputBytes: {input.Length}\n\n" +
            $"StackTrace:\n{ex}\n");

        crashes[sig] = new CrashSummary(sig, target, exType, ex.Message, topFrame, binPath, 1);
    }

    private static string ExtractTopPdfXFrame(Exception ex)
    {
        if (string.IsNullOrWhiteSpace(ex.StackTrace)) return "(no stack)";
        var lines = ex.StackTrace.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string line in lines)
        {
            if (line.Contains("PdfX.Core.", StringComparison.Ordinal))
                return line;
        }
        return lines.Length > 0 ? lines[0] : "(no stack)";
    }
}
