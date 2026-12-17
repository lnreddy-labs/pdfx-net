using System.Text;
using PdfX.Tests.Fixtures;
using SharpFuzz;

namespace PdfX.Fuzz;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        switch (args[0])
        {
            case "--emit-seeds":
                return EmitSeeds(args.Length > 1 ? args[1] : Path.Combine("tests", "PdfX.Fuzz", "seeds"));

            case "--mutate":
                return RunMutate(args[1..]);

            case "--sharpfuzz":
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("Usage: PdfX.Fuzz --sharpfuzz <lexer|parser|stream|redaction>");
                    return 2;
                }
                RunSharpFuzz(args[1].ToLowerInvariant());
                return 0;

            case "--repro":
                if (args.Length < 3)
                {
                    Console.Error.WriteLine("Usage: PdfX.Fuzz --repro <lexer|parser|stream|redaction> <file>");
                    return 2;
                }
                return RunRepro(args[1].ToLowerInvariant(), args[2]);

            default:
                Console.Error.WriteLine($"Unknown command '{args[0]}'.");
                PrintUsage();
                return 2;
        }
    }

    private static int EmitSeeds(string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        int count = 0;

        foreach (var sample in RealWorldPdfFactory.CreateAll())
        {
            string path = Path.Combine(outputDir, $"{sample.Name}.pdf");
            File.WriteAllBytes(path, sample.Bytes);
            count++;
        }

        // Additional compact syntax, content-stream, and filter seeds for lexer/stream/redaction targets
        var extraSeeds = new Dictionary<string, byte[]>
        {
            ["seed_lexer_tokens.bin"] = Encoding.ASCII.GetBytes("<< /Name#20Escaped (Literal \\(nested\\) \\012) /Hex <48656C6C6F> /Arr [1 -2 3.14 true false null 4 0 R] >> % comment\n"),
            ["seed_content_fake_redaction.bin"] = Encoding.ASCII.GetBytes("q 0 0 0 rg BT /F1 12 Tf 72 700 Td (Secret SSN: 123-45-6789) Tj ET Q\nq 0 0 0 rg 70 696 190 18 re f Q\n"),
            ["seed_stream_flate_predictor.bin"] = new byte[] { 0x01, 0x02, 0x04, 0x00, 0x00, 0x78, 0x9C, 0x63, 0x60, 0x60, 0x60, 0x00, 0x00, 0x00, 0x05, 0x00, 0x01 },
            ["seed_stream_asciihex.bin"] = Encoding.ASCII.GetBytes("\x0248656C6C6F2050646658>")
        };

        foreach (var (fileName, bytes) in extraSeeds)
        {
            File.WriteAllBytes(Path.Combine(outputDir, fileName), bytes);
            count++;
        }

        Console.WriteLine($"Emitted {count} fuzz seeds to '{outputDir}'.");
        return 0;
    }

    private static int RunMutate(string[] args)
    {
        string target = "all";
        long iterations = 0;
        double durationSeconds = 60;
        string seedsDir = Path.Combine("tests", "PdfX.Fuzz", "seeds");
        string crashesDir = Path.Combine("tests", "PdfX.Fuzz", "crashes");
        int rngSeed = 1337;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--target" when i + 1 < args.Length:
                    target = args[++i];
                    break;
                case "--iterations" when i + 1 < args.Length:
                    iterations = long.Parse(args[++i]);
                    durationSeconds = 0;
                    break;
                case "--duration" when i + 1 < args.Length:
                    durationSeconds = double.Parse(args[++i]);
                    break;
                case "--seeds" when i + 1 < args.Length:
                    seedsDir = args[++i];
                    break;
                case "--crashes" when i + 1 < args.Length:
                    crashesDir = args[++i];
                    break;
                case "--seed" when i + 1 < args.Length:
                    rngSeed = int.Parse(args[++i]);
                    break;
            }
        }

        return MutationRunner.Run(new MutationConfig(target, iterations, durationSeconds, seedsDir, crashesDir, rngSeed));
    }

    private static void RunSharpFuzz(string target)
    {
        Fuzzer.LibFuzzer.Run(span => FuzzTargets.RunTarget(target, span, swallowGraceful: true));
    }

    private static int RunRepro(string target, string filePath)
    {
        byte[] bytes = File.ReadAllBytes(filePath);
        Console.WriteLine($"Replaying {bytes.Length} bytes from '{filePath}' against target '{target}'...");
        try
        {
            FuzzTargets.RunTarget(target, bytes, swallowGraceful: false);
            Console.WriteLine("Result: completed without exception.");
            return 0;
        }
        catch (Exception ex) when (FuzzTargets.IsGracefulRejection(ex))
        {
            Console.WriteLine($"Result: graceful rejection ({ex.GetType().Name}): {ex.Message}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Result: UNEXPECTED CRASH ({ex.GetType().FullName}): {ex.Message}");
            Console.WriteLine(ex);
            return 1;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            PdfX.Fuzz — SharpFuzz + In-Process Mutation Fuzzing Harness for PdfX.Core

            Commands:
              --emit-seeds [dir]
                  Populate seed corpus (default: tests/PdfX.Fuzz/seeds).

              --mutate [--target lexer|parser|stream|redaction|all] [--duration <sec>] [--iterations <N>]
                       [--seeds <dir>] [--crashes <dir>] [--seed <int>]
                  Run the in-process random-mutation fuzzer and save unexpected-exception reproducers.

              --sharpfuzz <lexer|parser|stream|redaction>
                  Run a SharpFuzz LibFuzzer target (intended to be invoked via libfuzzer-dotnet).

              --repro <lexer|parser|stream|redaction> <file>
                  Replay a saved crash reproducer and print the full exception trace.
            """);
    }
}
