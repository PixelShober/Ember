namespace Ember.Core.Tests;

/// <summary>Qwen4-35B-A3B (MoE, two files, own profiles) and the llama.cpp builds with PR #33682.</summary>
public class Qwen4Tests
{
    static ModelState Qwen4(UserSettings s) => Models.List(s, new TeamConfig()).Single(m => m.Id == "qwen4-35b-a3b");

    [Fact]
    public void Qwen4_is_built_in_with_both_files()
    {
        var dir = Directory.CreateTempSubdirectory("ember-qwen4-").FullName;
        try
        {
            var s = new UserSettings { ModelsDir = dir };
            var qwen = Qwen4(s);
            Assert.Equal(Path.Combine(dir, "Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf"), qwen.Path);
            Assert.Equal(new[] { Path.Combine(dir, "Qwen4-35B-A3B-UD-IQ4_XS-00002-of-00002.gguf") }, qwen.PartPaths);
            Assert.False(qwen.Downloaded);

            // Only the first file: not there yet, llama.cpp would miss the n-gram table.
            File.WriteAllText(qwen.Path, "GGUF1");
            Assert.False(Qwen4(s).Downloaded);

            File.WriteAllText(qwen.PartPaths![0], "GGUF22");
            qwen = Qwen4(s);
            Assert.True(qwen.Downloaded);
            Assert.Equal(11, qwen.Size);   // both files together
            Assert.Equal("qwen4-35b-a3b", qwen.Alias);
            Assert.True(qwen.Mtp);
            Assert.EndsWith("/mmproj-F16.gguf", qwen.MmprojUrl);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Qwen4_downloads_both_files_with_checksums()
    {
        var steps = Models.DownloadSteps(Models.Qwen4, @"C:\models", EffectiveSettings.Build(new UserSettings(), new TeamConfig()));
        Assert.Equal(3, steps.Count);   // download (both files), verify, vision projector
        Assert.Equal(64, Models.Qwen4.Sha256!.Length);
        Assert.Equal(64, Models.Qwen4.Parts!.Single().Sha256!.Length);
        Assert.EndsWith("-00002-of-00002.gguf", Models.Qwen4.Parts![0].Url);
    }

    [Fact]
    public void Qwen4_profiles_use_q8_cache_and_let_llama_cpp_fit_the_experts()
    {
        var s = new UserSettings { ModelsDir = @"C:\models" };
        var qwen = Qwen4(s);
        Assert.Equal(new[] { 131072, 196608, 262144 }, LlamaCpp.ProfilesFor(qwen).Select(p => p.Context));
        Assert.All(LlamaCpp.ProfilesFor(qwen), p => Assert.Equal("q8_0", p.KvCache));

        // Not picked yet: Qwen4 starts with its own default (128K), the other model keeps "lang".
        Assert.Equal("standard", LlamaCpp.Profile(s, qwen).Id);
        var qwen38 = Models.List(s, new TeamConfig()).Single(m => m.Id == "qwen3.8-27b");
        Assert.Equal(163840, LlamaCpp.Profile(s, qwen38).Context);
        s.LlamaProfile = "max";
        s.LlamaProfileChosen = true;
        Assert.Equal(262144, LlamaCpp.Profile(s, qwen).Context);

        var args = LlamaCpp.ServerArgs(qwen, LlamaCpp.Profile("standard", qwen), 8080, "");
        string Next(string flag) => args[args.IndexOf(flag) + 1];
        Assert.DoesNotContain("-ngl", args);   // --fit only works while -ngl is not set
        Assert.DoesNotContain("-ot", args);    // the n-gram table is input-layer, llama.cpp keeps it on the CPU anyway
        Assert.Equal("131072", Next("-c"));
        Assert.Equal("q8_0", Next("-ctk"));
        Assert.Equal("q8_0", Next("-ctv"));
        Assert.Equal("on", Next("--lazy-mode"));
        Assert.Equal("mmap", Next("--load-mode"));
        Assert.Equal("draft-mtp", Next("--spec-type"));
        Assert.Contains("--no-mmproj-offload", args);
        Assert.EndsWith("-00001-of-00002.gguf", Next("-m"));

        var max = LlamaCpp.ServerArgs(qwen, LlamaCpp.Profile("max", qwen), 8080, "");
        Assert.Equal("262144", max[max.IndexOf("-c") + 1]);
        Assert.DoesNotContain("--spec-type", max);

        // The dense model still goes fully onto the GPU.
        Assert.Contains("-ngl", LlamaCpp.ServerArgs(qwen38, LlamaCpp.Profile("standard", qwen38), 8080, ""));
    }

    [Fact]
    public void Picked_qwen4_file_gets_the_moe_settings()
    {
        var dir = Directory.CreateTempSubdirectory("ember-qwen4-local-").FullName;
        try
        {
            var file = Path.Combine(dir, "Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf");
            File.WriteAllText(file, "GGUF");
            File.WriteAllText(Path.Combine(dir, "Qwen4-35B-A3B-UD-IQ4_XS-00002-of-00002.gguf"), "GGUF");
            var s = new UserSettings { ModelsDir = Path.Combine(dir, "leer") };
            Models.AddLocal(s, file);
            var qwen = Models.List(s, new TeamConfig()).Single(m => m.Path.Equals(file, StringComparison.OrdinalIgnoreCase));
            Assert.True(qwen.Local && qwen.Downloaded);
            Assert.Equal("qwen4-35b-a3b", qwen.Alias);
            Assert.Equal(131072, LlamaCpp.ProfilesFor(qwen)[0].Context);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Pr_builds_get_their_own_tag()
    {
        const string base_ = "https://github.com/PixelShober/Ember/releases/download/llama-b13041-pr33682/";
        var release = new ReleaseInfo("llama-b13041-pr33682", new[]
        {
            base_ + "llama-b13041-pr33682-bin-win-cuda-13.5-x64.zip",
            base_ + "cudart-llama-bin-win-cuda-13.5-x64.zip",
            base_ + "pr33682.diff",
            base_ + "SHA256SUMS.txt",
        });
        Assert.Equal("b13041+pr33682", LlamaCpp.InstallTag(release));
        Assert.Equal("b13041", LlamaCpp.InstallTag(new ReleaseInfo("b13041", Array.Empty<string>())));
        Assert.True(LlamaCpp.IsPrBuild("b13041+pr33682"));
        Assert.False(LlamaCpp.IsPrBuild("b13041"));

        var (zip, cudart) = LlamaCpp.TryPickAssets(release.AssetUrls, "cuda", "13.2")!.Value;
        Assert.EndsWith("llama-b13041-pr33682-bin-win-cuda-13.5-x64.zip", zip);
        Assert.EndsWith("cudart-llama-bin-win-cuda-13.5-x64.zip", cudart);
        Assert.Null(LlamaCpp.TryPickAssets(release.AssetUrls, "vulkan", null));

        Assert.Equal("official", LlamaCpp.Source(new UserSettings()));
        Assert.Equal("pr", LlamaCpp.Source(new UserSettings { LlamaSource = "pr" }));
        Assert.Equal("official", LlamaCpp.Source(new UserSettings { LlamaSource = "unsinn" }));
    }

    [Fact]
    public void Server_log_tells_where_the_weights_are()
    {
        Assert.Equal(("CUDA0", 17890.12), LlamaCpp.WeightBuffer("load_tensors:        CUDA0 model buffer size = 17890.12 MiB"));
        Assert.Equal(("CPU_Mapped", 10990.5), LlamaCpp.WeightBuffer("0.01.234.567 I load_tensors:   CPU_Mapped model buffer size = 10990.50 MiB"));
        Assert.Null(LlamaCpp.WeightBuffer("llama_kv_cache:      CUDA0 KV buffer size =  1360.00 MiB"));

        var w = new LlamaCpp.Weights();
        foreach (var line in new[]
        {
            "load_tensors:        CUDA0 model buffer size = 16000.00 MiB",
            "load_tensors:   CPU_Mapped model buffer size =   500.00 MiB",
            "load_tensors:   CPU_Mapped model buffer size = 10990.50 MiB",
            "load_tensors:    CUDA_Host model buffer size =   100.00 MiB",
            "llama_context:  CUDA0 compute buffer size =   900.00 MiB",
        }) w.Add(line);
        Assert.Equal(16000.0, w.Gpu);
        Assert.Equal(11590.5, w.Host);
    }

    [Fact]
    public void Pr_state_says_when_the_official_build_is_enough()
    {
        static System.Text.Json.JsonElement Pull(string json) => System.Text.Json.JsonDocument.Parse(json).RootElement;

        var open = LlamaCpp.PrStateFrom(Pull("""{"state":"open","merged":false,"merged_at":null}"""), null, null);
        Assert.Equal(new LlamaPrState(33682, "open", null, null), open);

        var closed = LlamaCpp.PrStateFrom(Pull("""{"state":"closed","merged":false,"merged_at":null}"""), null, null);
        Assert.Equal("closed", closed.State);

        var merged = Pull("""{"state":"closed","merged":true,"merged_at":"2026-12-20T14:05:00Z","merge_commit_sha":"abc"}""");
        // Merged, but the newest official build is older than the merge.
        var waiting = LlamaCpp.PrStateFrom(merged, "b13100", "behind");
        Assert.Equal("merged", waiting.State);
        Assert.Equal(new DateTime(2026, 12, 20, 14, 5, 0, DateTimeKind.Utc), waiting.MergedAt);
        Assert.Null(waiting.OfficialTag);
        Assert.Null(LlamaCpp.PrStateFrom(merged, null, null).OfficialTag);

        // The official build contains the merge commit: "official" is enough.
        Assert.Equal("b13120", LlamaCpp.PrStateFrom(merged, "b13120", "ahead").OfficialTag);
        Assert.Equal("b13120", LlamaCpp.PrStateFrom(merged, "b13120", "identical").OfficialTag);
    }
}
