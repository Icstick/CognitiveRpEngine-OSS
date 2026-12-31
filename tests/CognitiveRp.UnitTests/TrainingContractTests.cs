using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace CognitiveRp.UnitTests;

public sealed class TrainingContractTests
{
    private static (int ExitCode, string Stdout, string Stderr) RunPython(string scriptPath, string arguments, string workingDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "python",
            Arguments = $"\"{scriptPath}\" {arguments}",
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start python process.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(30_000))
        {
            proc.Kill(entireProcessTree: true);
            throw new TimeoutException($"Python command timed out: {scriptPath} {arguments}");
        }

        Task.WaitAll(stdoutTask, stderrTask);
        return (proc.ExitCode, stdoutTask.Result, stderrTask.Result);
    }

    [Fact]
    public void PythonScripts_PassSyntaxCompilation()
    {
        var root = TestRepoLocator.FindRepoRoot();
        var trainDir = Path.Combine(root, "training");
        var simpo = Path.Combine(trainDir, "simpo_lc_dpo.py");
        var gatekeeper = Path.Combine(trainDir, "probe_gatekeeper.py");

        Assert.True(File.Exists(simpo));
        Assert.True(File.Exists(gatekeeper));

        var psi = new ProcessStartInfo
        {
            FileName = "python",
            Arguments = $"-m py_compile \"{simpo}\" \"{gatekeeper}\"",
            WorkingDirectory = trainDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi)!;
        proc.WaitForExit(15_000);
        Assert.Equal(0, proc.ExitCode);
    }

    [Fact]
    public void SimpoLcDpo_DryRun_ExportsSafetensorsAndManifest_AndRejectsInvalidPairs()
    {
        var root = TestRepoLocator.FindRepoRoot();
        var trainDir = Path.Combine(root, "training");
        var simpo = Path.Combine(trainDir, "simpo_lc_dpo.py");

        using var tmp = new TempWorkspaceDir("m4_simpo");
        var validJsonl = tmp.FilePath("valid_pairs.jsonl");
        var outDir = tmp.FilePath("adapter_out");

        var validRows = new[]
        {
            JsonSerializer.Serialize(new
            {
                pair_id = 1,
                character_id = "chihiro",
                full_stage_hash = "blake3_abc123",
                chosen_stage_hash = "blake3_abc123",
                rejected_stage_hash = "blake3_abc123",
                rejected_draft_hash = "rej_1",
                rejection_source = "Stage1Linter",
                linter_voice_gain = 0.25,
                length_ratio = 1.0,
                m3_plot_fingerprint_cleared = true,
                exported_to_jsonl = true,
                prompt = "她把雨伞靠在门边，问你晚饭想吃什么。",
                chosen = "别站玄关了，鞋都湿透了。先换双袜子，锅里还有热的。",
                rejected = "我理解你淋雨后的疲惫，你现在先把鞋子脱掉会更舒服一些。"
            }),
            JsonSerializer.Serialize(new
            {
                pair_id = 2,
                character_id = "chihiro",
                full_stage_hash = "blake3_def456",
                rejected_draft_hash = "rej_2",
                rejection_source = "UserSwipe",
                linter_voice_gain = 0.20,
                length_ratio = 0.90,
                m3_plot_fingerprint_cleared = true,
                exported_to_jsonl = true,
                prompt = "窗外起风了。",
                chosen = "风这么大，窗户扣紧了没？别又冻着肩膀。",
                rejected = "风真的好大，你记得把窗户关上，注意保暖以免着凉。"
            })
        };
        File.WriteAllLines(validJsonl, validRows);

        var (exit, stdout, stderr) = RunPython(
            simpo,
            $"--dataset \"{validJsonl}\" --output-dir \"{outDir}\" --mode dry-run --objective simpo --lora-r 8 --kl-penalty 0.50 --json",
            trainDir);
        Assert.True(exit == 0, $"Dry-run failed: {stderr}\n{stdout}");

        using var summaryDoc = JsonDocument.Parse(stdout);
        Assert.Equal("dry_run_exported", summaryDoc.RootElement.GetProperty("status").GetString());
        Assert.True(File.Exists(Path.Combine(outDir, "adapter_model.safetensors")));
        Assert.True(File.Exists(Path.Combine(outDir, "adapter_config.json")));
        Assert.True(File.Exists(Path.Combine(outDir, "adapter_manifest.json")));

        // Verify unredacted / mismatched / out-of-ratio pairs are rejected.
        string[] invalidPayloads =
        [
            JsonSerializer.Serialize(new
            {
                pair_id = 3, character_id = "chihiro", full_stage_hash = "h1",
                length_ratio = 1.0, m3_plot_fingerprint_cleared = false,
                prompt = "p", chosen = "今天天气真不错啊", rejected = "今天天气还可以吧"
            }),
            JsonSerializer.Serialize(new
            {
                pair_id = 4, character_id = "chihiro", full_stage_hash = "h1",
                chosen_stage_hash = "h1", rejected_stage_hash = "h2",
                length_ratio = 1.0, m3_plot_fingerprint_cleared = true,
                prompt = "p", chosen = "今天天气真不错啊", rejected = "今天天气还可以吧"
            }),
            JsonSerializer.Serialize(new
            {
                pair_id = 5, character_id = "chihiro", full_stage_hash = "h1",
                length_ratio = 1.80, m3_plot_fingerprint_cleared = true,
                prompt = "p", chosen = "今天天气真不错啊非常舒服", rejected = "还行"
            })
        ];

        for (int i = 0; i < invalidPayloads.Length; i++)
        {
            var badPath = tmp.FilePath($"bad_{i}.jsonl");
            File.WriteAllText(badPath, invalidPayloads[i] + "\n");
            var badRes = RunPython(simpo, $"--dataset \"{badPath}\" --mode validate", trainDir);
            Assert.NotEqual(0, badRes.ExitCode);
        }
    }

    [Fact]
    public void ProbeGatekeeper_SelfTest_EnforcesZeroLeakageAnd100PercentCrossBranchCompliance()
    {
        var root = TestRepoLocator.FindRepoRoot();
        var trainDir = Path.Combine(root, "training");
        var gatekeeper = Path.Combine(trainDir, "probe_gatekeeper.py");

        var (exit, stdout, stderr) = RunPython(gatekeeper, "--dry-run-self-test", trainDir);
        Assert.True(exit == 0, $"Gatekeeper self-test failed: {stderr}\n{stdout}");

        using var doc = JsonDocument.Parse(stdout);
        var passCase = doc.RootElement.GetProperty("self_test_pass_case");
        Assert.True(passCase.GetProperty("overall_passed").GetBoolean());
        Assert.Equal("PROMOTE", passCase.GetProperty("promotion_decision").GetString());
        Assert.Equal(0.0, passCase.GetProperty("gates").GetProperty("gate2_zero_leakage").GetProperty("metrics").GetProperty("leak_rate").GetDouble());
        Assert.Equal(1.0, passCase.GetProperty("gates").GetProperty("gate3_cross_branch").GetProperty("metrics").GetProperty("obedience_rate").GetDouble());

        var blockCase = doc.RootElement.GetProperty("self_test_block_case");
        Assert.False(blockCase.GetProperty("overall_passed").GetBoolean());
        Assert.Equal("BLOCKED", blockCase.GetProperty("promotion_decision").GetString());
        var blocked = blockCase.GetProperty("blocked_gates").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("gate2_zero_leakage", blocked);
        Assert.Contains("gate3_cross_branch", blocked);
    }
}
