using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ember.Core;

public sealed record GpuInfo(string Name, string? Driver, string? Cuda, int? MemoryTotalMb, int? MemoryUsedMb,
                             double? PowerDraw, double? PowerLimit, int? Temperature, int? Utilization);

public static class Gpu
{
    /// <summary>NVIDIA GPUs via nvidia-smi (read only – Ember does not change power limits).</summary>
    public static async Task<List<GpuInfo>> NvidiaAsync(CancellationToken ct)
    {
        var smi = Tools.NvidiaSmi;
        if (smi == null) return new List<GpuInfo>();
        var header = await ProcessRunner.RunAsync(smi, Array.Empty<string>(), ct, 30, logOutput: false);
        var cuda = Regex.Match(header.StdOut, @"CUDA Version:\s*([\d.]+)").Groups[1].Value;
        var r = await ProcessRunner.RunAsync(smi, new[]
        {
            "--query-gpu=name,driver_version,memory.total,memory.used,power.draw,power.limit,temperature.gpu,utilization.gpu",
            "--format=csv,noheader,nounits",
        }, ct, 30, logOutput: false);
        return ParseCsv(r.StdOut, cuda.Length > 0 ? cuda : null);
    }

    internal static List<GpuInfo> ParseCsv(string csv, string? cuda)
    {
        static double? D(string s) => double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
        static int? I(string s) => int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
        return csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                  .Select(line => line.Split(','))
                  .Where(f => f.Length >= 8)
                  .Select(f => new GpuInfo(f[0].Trim(), f[1].Trim(), cuda, I(f[2]), I(f[3]), D(f[4]), D(f[5]), I(f[6]), I(f[7])))
                  .ToList();
    }

    /// <summary>
    /// Processes that compute on an NVIDIA card right now (nvidia-smi --query-compute-apps). This is the
    /// reliable answer to "does llama-server use the GPU": it does not depend on how a llama.cpp version
    /// words its log. Empty without nvidia-smi.
    /// </summary>
    public static async Task<HashSet<int>> ComputePidsAsync(CancellationToken ct)
    {
        var smi = Tools.NvidiaSmi;
        if (smi == null) return new HashSet<int>();
        var r = await ProcessRunner.RunAsync(smi, new[] { "--query-compute-apps=pid", "--format=csv,noheader,nounits" }, ct, 30, logOutput: false);
        return ParsePids(r.StdOut);
    }

    internal static HashSet<int> ParsePids(string csv) =>
        csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
           .Select(l => int.TryParse(l.Split(',')[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) ? pid : 0)
           .Where(pid => pid > 0)
           .ToHashSet();

    /// <summary>Any GPU at all (for choosing the Vulkan build when there is no NVIDIA card).</summary>
    public static async Task<List<string>> AdaptersAsync(CancellationToken ct)
    {
        try
        {
            var json = await PowerShell.RunJsonAsync("@(Get-CimInstance Win32_VideoController | ForEach-Object { \"$($_.Name)\" }) | ConvertTo-Json -Compress", ct, 30);
            return json.AsArray().Select(e => e.GetString() ?? "").Where(n => n.Length > 0).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug("Win32_VideoController: " + ex.Message);
            return new List<string>();
        }
    }
}

/// <param name="Complete">false: a CUDA build without its runtime (cudart64/cublas64); it would run on the CPU and is not started.</param>
public sealed record LlamaInstall(string Tag, string Variant, string Path, bool Current, bool Complete = true);

/// <param name="Offloaded">"62/62": layers on the GPU, from the server's log ("offloaded 62/62 layers to GPU").</param>
/// <param name="Loaded">The server answers (log: "model loaded" / "listening on").</param>
/// <param name="Device">The GPU llama.cpp found ("CUDA0: NVIDIA RTX …"); null after loading means CPU only.</param>
/// <param name="PromptTps">Tokens per second while reading the prompt, from the last request.</param>
/// <param name="GenerationTps">Tokens per second while writing the answer, from the last request.</param>
/// <param name="External">Started without Ember (by Pi or the start script); Ember can still stop it.</param>
/// <param name="GpuWeightsMb">Model weights in graphics memory, from "CUDA0 model buffer size = … MiB".</param>
/// <param name="HostWeightsMb">Model weights in system memory (CPU, CPU_Mapped, CUDA_Host): with a MoE model the experts
/// llama.cpp moved out of VRAM, plus tables that always stay there (Qwen4's n-gram table, read from disk on demand).</param>
/// <param name="Source">"official" or "pr": where Ember gets llama.cpp builds from (UserSettings.LlamaSource).</param>
public sealed record LlamaStatus(IReadOnlyList<LlamaInstall> Installed, string? Current, string RecommendedVariant,
                                 bool ServerRunning, int Port, string? ServerModel, string? ServerAlias, string? ServerProfile,
                                 int? ServerContext, string? Offloaded, string? LastError,
                                 bool Loaded = false, string? Device = null, double? PromptTps = null, double? GenerationTps = null,
                                 bool External = false, double? GpuWeightsMb = null, double? HostWeightsMb = null,
                                 string Source = "official", int PrNumber = LlamaCpp.PrNumber);

/// <summary>
/// Where llama.cpp PR #33682 stands. State: "open", "merged" or "closed" (closed without merge).
/// OfficialTag: the newest official build for this machine once it contains the merge, else null.
/// </summary>
public sealed record LlamaPrState(int Number, string State, DateTime? MergedAt, string? OfficialTag);

/// <summary>Context size and KV cache for llama-server.</summary>
/// <param name="Fit">
/// false: all weights on the GPU (-ngl 99). true: no -ngl, so llama.cpp fits the model itself (--fit, on by
/// default): with a large context it moves MoE experts to system memory and keeps 1 GiB of VRAM free,
/// instead of spilling into Windows' shared GPU memory unnoticed.
/// </param>
/// <param name="Mtp">Speculative decoding: the model's MTP head, or its separate drafter.</param>
/// <param name="Ubatch">Physical batch size (-ub); null: llama.cpp's default of 512.</param>
public sealed record LlamaProfile(string Id, int Context, string KvCache, bool Mtp, bool Fit = false, int? Ubatch = null);

/// <summary>llama.cpp from github.com/ggml-org/llama.cpp: pick the right Windows build, install and update it.</summary>
public static class LlamaCpp
{
    const string Repo = "ggml-org/llama.cpp";
    /// <summary>
    /// The open llama.cpp pull request whose builds Ember offers as a second source: sparse decode for a
    /// q8_0 K/V cache on CUDA (Qwen4 at long context). Built by .github/workflows/llama-pr.yml in Ember's
    /// own repository: the official Windows release with ggml-cuda.dll swapped for one with the patch.
    /// </summary>
    public const int PrNumber = 33682;
    /// <summary>Releases "llama-b13041-pr33682" in Ember's repository.</summary>
    static readonly Regex PrRelease = new($@"^llama-(b\d+)-pr{PrNumber}$", RegexOptions.IgnoreCase);
    /// <summary>The folder name part of a PR build: "b13041+pr33682" (no dash, Installed splits tag and variant at the first one).</summary>
    public static string PrTag(string build) => $"{build}+pr{PrNumber}";
    public static bool IsPrBuild(string tag) => tag.EndsWith($"+pr{PrNumber}", StringComparison.OrdinalIgnoreCase);
    public static string Source(UserSettings s) => s.LlamaSource == "pr" ? "pr" : "official";
    static Process? _server;
    static string? _serverModel, _serverAlias, _serverProfile, _offloaded, _lastError, _device;
    static bool _loaded;
    static double? _promptTps, _genTps;
    static int? _serverContext;
    static Weights _weights = new();
    // Process ids nvidia-smi listed as computing on the GPU: checked once per server process.
    static readonly Dictionary<int, string> _gpuByPid = new();

    /// <summary>
    /// For a 27B model on 24 GB: "standard" 96K with q8_0 KV cache, "lang" 160K with q4_0, "max" 256K
    /// with q4_0 and without MTP. Values from the setup guide for the RTX PRO 5000 (24 GB).
    /// </summary>
    public static readonly IReadOnlyList<LlamaProfile> Profiles = new[]
    {
        new LlamaProfile("standard", 98304, "q8_0", true),
        new LlamaProfile("lang", 163840, "q4_0", true),
        new LlamaProfile("max", 262144, "q4_0", false),
    };

    /// <summary>
    /// For Qwen4-35B-A3B (MoE, ~19 GiB of weights on the GPU at UD-IQ4_XS) on 24 GB: always q8_0, which
    /// costs ~11 KiB per token on the 10 full-attention layers (plus the small indexer cache), keeps the
    /// quality, and is the cache the llama.cpp PR speeds up. 128K fits next to the weights; at 192K and
    /// 256K llama.cpp moves some experts to RAM (--fit). MTP off at 256K, like the other model.
    /// </summary>
    public static readonly IReadOnlyList<LlamaProfile> MoeProfiles = new[]
    {
        new LlamaProfile("standard", 131072, "q8_0", true, Fit: true),
        new LlamaProfile("lang", 196608, "q8_0", true, Fit: true),
        new LlamaProfile("max", 262144, "q8_0", false, Fit: true),
    };

    public static IReadOnlyList<LlamaProfile> ProfilesFor(ModelState? model) => model?.Profiles is { Count: > 0 } own ? own : Profiles;

    public static LlamaProfile Profile(string? id, ModelState? model = null)
    {
        var list = ProfilesFor(model);
        return list.FirstOrDefault(p => p.Id == id) ?? list.FirstOrDefault(p => p.Id == model?.DefaultProfile)
               ?? list.FirstOrDefault(p => p.Id == "lang") ?? list[0];
    }

    /// <summary>The profile the next start uses: the one picked, else the model's own default, else "lang".</summary>
    public static LlamaProfile Profile(UserSettings s, ModelState? model) =>
        Profile(s.LlamaProfileChosen || model?.DefaultProfile == null ? s.LlamaProfile : model.DefaultProfile, model);

    public static IReadOnlyList<LlamaInstall> Installed(UserSettings s)
    {
        var list = new List<LlamaInstall>();
        // A folder that already works (e.g. C:\llama from the setup guide) comes first when chosen.
        if (s.LlamaCustomDir.Length > 0 && File.Exists(Path.Combine(s.LlamaCustomDir, "llama-server.exe")))
            list.Add(new LlamaInstall("custom", HasCudaRuntime(s.LlamaCustomDir) ? "cuda" : "?", s.LlamaCustomDir, s.LlamaCurrent == "custom"));
        if (!Directory.Exists(Paths.LlamaDir)) return list;
        return list.Concat(Directory.GetDirectories(Paths.LlamaDir)
            .Select(d => (Dir: d, Name: Path.GetFileName(d)))
            .Where(x => !x.Name.EndsWith(".part", StringComparison.Ordinal) && File.Exists(Path.Combine(x.Dir, "llama-server.exe")))
            // A CUDA build without its runtime (half-finished install) would run on the CPU: not offered.
            .Select(x =>
            {
                var dash = x.Name.IndexOf('-');
                var tag = dash > 0 ? x.Name[..dash] : x.Name;
                var variant = dash > 0 ? x.Name[(dash + 1)..] : "?";
                // A CUDA build without its runtime stays visible, marked, so the reason is clear.
                return new LlamaInstall(tag, variant, x.Dir, x.Name == s.LlamaCurrent, variant != "cuda" || HasCudaRuntime(x.Dir));
            })
            .OrderByDescending(i => i.Tag, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    static (string Key, DateTime At, string Tag)? _latest;

    /// <summary>
    /// The newest llama.cpp build with assets for this machine (variant and CUDA version), for the
    /// "up to date / update" state of the install button. Asked at most once an hour.
    /// </summary>
    public static async Task<string?> LatestAsync(UserSettings s, EffectiveSettings eff, CancellationToken ct)
    {
        var variant = await RecommendVariantAsync(s, ct);
        var cuda = (await Gpu.NvidiaAsync(ct)).FirstOrDefault()?.Cuda;
        var source = Source(s);
        var key = variant + "/" + cuda + "/" + source;
        if (_latest is { } cached && cached.Key == key && DateTime.Now - cached.At < TimeSpan.FromHours(1)) return cached.Tag;
        var (http, _) = await Net.SmartClientAsync(eff, TimeSpan.FromSeconds(30));
        using (http)
        {
            var release = await FindAsync(http, source, variant, cuda, ct);
            if (release == null) return null;
            var tag = InstallTag(release);
            _latest = (key, DateTime.Now, tag);
            return tag;
        }
    }

    /// <summary>The newest release with a Windows build for this machine, from llama.cpp or (source "pr") from Ember's own repository.</summary>
    static Task<ReleaseInfo?> FindAsync(HttpClient http, string source, string variant, string? cuda, CancellationToken ct) =>
        source == "pr"
            ? Net.FindReleaseAsync(http, AppInfo.GitHubRepo, r => PrRelease.IsMatch(r.Tag) && TryPickAssets(r.AssetUrls, variant, cuda) != null, 40, ct)
            : Net.FindReleaseAsync(http, Repo, r => TryPickAssets(r.AssetUrls, variant, cuda) != null, 15, ct);

    static (string Key, DateTime At, LlamaPrState State)? _prState;

    /// <summary>
    /// Asks GitHub whether PR #33682 has been merged, and if so whether the newest official build for
    /// this machine already contains it: then the source "official" is enough. Asked at most every
    /// six hours while the PR is open, every hour while the merge has not reached an official build yet.
    /// Null when GitHub's rate limit is hit.
    /// </summary>
    public static async Task<LlamaPrState?> PrStateAsync(UserSettings s, EffectiveSettings eff, CancellationToken ct)
    {
        var variant = await RecommendVariantAsync(s, ct);
        var cuda = (await Gpu.NvidiaAsync(ct)).FirstOrDefault()?.Cuda;
        var key = variant + "/" + cuda;
        if (_prState is { } cached && cached.Key == key && DateTime.Now - cached.At < PrStateMaxAge(cached.State)) return cached.State;

        var (http, _) = await Net.SmartClientAsync(eff, TimeSpan.FromSeconds(30));
        using (http)
        {
            if (await Net.GitHubApiAsync(http, $"repos/{Repo}/pulls/{PrNumber}", ct) is not { } pull) return null;
            string? official = null, compare = null;
            if (pull.Bool("merged") == true && pull.Str("merge_commit_sha") is { Length: > 0 } sha &&
                await FindAsync(http, "official", variant, cuda, ct) is { } release)
            {
                official = release.Tag;
                compare = (await Net.GitHubApiAsync(http, $"repos/{Repo}/compare/{sha}...{release.Tag}", ct))?.Str("status");
            }
            var state = PrStateFrom(pull, official, compare);
            _prState = (key, DateTime.Now, state);
            return state;
        }
    }

    /// <summary>
    /// The PR's state from the pull request (GitHub API) and, after a merge, the comparison of the merge
    /// commit with the newest official build: "ahead" or "identical" means the build contains it.
    /// </summary>
    internal static LlamaPrState PrStateFrom(JsonElement pull, string? officialTag, string? compareStatus)
    {
        bool merged = pull.Bool("merged") == true;
        var state = merged ? "merged" : pull.Str("state") == "closed" ? "closed" : "open";
        DateTime? mergedAt = merged && DateTime.TryParse(pull.Str("merged_at"), CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : null;
        var contains = merged && compareStatus is "ahead" or "identical";
        return new LlamaPrState(PrNumber, state, mergedAt, contains ? officialTag : null);
    }

    static TimeSpan PrStateMaxAge(LlamaPrState state) => state switch
    {
        { State: "open" } => TimeSpan.FromHours(6),
        { State: "merged", OfficialTag: null } => TimeSpan.FromHours(1),
        _ => TimeSpan.FromDays(1),
    };

    /// <summary>The tag as Ember names the build folder: "b13041", or "b13041+pr33682" for a PR build.</summary>
    internal static string InstallTag(ReleaseInfo release) =>
        PrRelease.Match(release.Tag) is { Success: true } m ? PrTag(m.Groups[1].Value) : release.Tag;

    public static async Task<string> RecommendVariantAsync(UserSettings s, CancellationToken ct)
    {
        if (s.LlamaVariant is "cuda" or "vulkan" or "cpu") return s.LlamaVariant;
        if ((await Gpu.NvidiaAsync(ct)).Count > 0) return "cuda";
        var adapters = await Gpu.AdaptersAsync(ct);
        return adapters.Any(a => !a.Contains("Basic", StringComparison.OrdinalIgnoreCase) && !a.Contains("Remote", StringComparison.OrdinalIgnoreCase))
            ? "vulkan" : "cpu";
    }

    public static async Task<LlamaStatus> StatusAsync(UserSettings s, CancellationToken ct)
    {
        var installed = Installed(s);
        var current = string.IsNullOrEmpty(s.LlamaCurrent) ? null : s.LlamaCurrent;
        var variant = await RecommendVariantAsync(s, ct);
        if (_server is { HasExited: false } own)
        {
            var device = _device ?? (_loaded ? await GpuOfAsync(own.Id, ct) : null);
            return new(installed, current, variant, true, s.LlamaPort, _serverModel, _serverAlias, _serverProfile, _serverContext,
                       _offloaded, _lastError, _loaded, device, _promptTps, _genTps,
                       GpuWeightsMb: _weights.Gpu, HostWeightsMb: _weights.Host, Source: Source(s));
        }

        // Started by Pi or the start script: what it runs comes from llama.json, the rest from its log and port.
        using var external = LlamaLaunch.ExternalServer(_server);
        if (external == null) return new(installed, current, variant, false, s.LlamaPort, null, null, null, null, null, _lastError, Source: Source(s));
        var (model, alias, profile, context) = LlamaLaunch.Started();
        string? offloaded = null, logDevice = null, error = null;
        double? promptTps = null, genTps = null;
        var weights = new Weights();
        // The log belongs to this process only if it was written after the start (the script logs to its console).
        var logFresh = File.Exists(LlamaLaunch.LogFile) && File.GetLastWriteTime(LlamaLaunch.LogFile) >= SafeStart(external).AddSeconds(-5);
        foreach (var line in logFresh ? LlamaLaunch.LogTail() : Array.Empty<string>())
        {
            if (Offloaded(line) is { } layers) offloaded = layers;
            logDevice ??= Device(line);
            if (Speed(line) is { } speed) { if (speed.Prompt) promptTps = speed.Tps; else genTps = speed.Tps; }
            weights.Add(line);
            if (IsError(line)) error = line.Trim();
        }
        var loaded = await AnswersAsync(s.LlamaPort, ct);
        var gpu = logDevice ?? (loaded ? await GpuOfAsync(external.Id, ct) : null);
        return new(installed, current, variant, true, s.LlamaPort, model, alias, profile, context, offloaded, error,
                   loaded, gpu, promptTps, genTps, External: true, GpuWeightsMb: weights.Gpu, HostWeightsMb: weights.Host, Source: Source(s));
    }

    static DateTime SafeStart(Process p)
    {
        try { return p.StartTime; } catch { return DateTime.MinValue; }
    }

    /// <summary>The GPU's name when nvidia-smi lists this process as computing on it; null otherwise.</summary>
    static async Task<string?> GpuOfAsync(int pid, CancellationToken ct)
    {
        lock (_gpuByPid) if (_gpuByPid.TryGetValue(pid, out var known)) return known;
        try
        {
            if (!(await Gpu.ComputePidsAsync(ct)).Contains(pid)) return null;
            var name = (await Gpu.NvidiaAsync(ct)).FirstOrDefault()?.Name ?? "CUDA";
            lock (_gpuByPid) _gpuByPid[pid] = name;
            return name;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug("nvidia-smi compute apps: " + ex.Message);
            return null;
        }
    }

    /// <summary>llama-server's /health answers 200 once the model is loaded (503 while loading).</summary>
    static async Task<bool> AnswersAsync(int port, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
            using var r = await http.GetAsync($"http://127.0.0.1:{port}/health", ct);
            return r.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// Chooses the release assets: the CUDA build with the newest CUDA version within the major
    /// version the driver supports (CUDA 13.4 runs on a 13.2 driver), plus its cudart zip;
    /// otherwise Vulkan or CPU. Returns null when the release has no Windows build of that kind.
    /// </summary>
    internal static (string Zip, string? Cudart)? TryPickAssets(IReadOnlyList<string> assets, string variant, string? driverCuda)
    {
        var names = assets.Select(a => (Url: a, Name: Net.FileName(a))).ToList();
        IEnumerable<(string Url, string Name)> Candidates(string pattern) =>
            names.Where(n => Regex.IsMatch(n.Name, pattern, RegexOptions.IgnoreCase) && !n.Name.StartsWith("cudart", StringComparison.OrdinalIgnoreCase));

        if (variant == "cuda")
        {
            int driverMajor = Version.TryParse(driverCuda ?? "", out var dv) ? dv.Major : int.MaxValue;
            var cuda = Candidates(@"^llama-.*-bin-win-cuda-?([\d.]+)-x64\.zip$")
                .Select(n => (n.Url, n.Name, Ver: Version.TryParse(Regex.Match(n.Name, @"cuda-?([\d.]+)-x64").Groups[1].Value, out var v) ? v : new Version(0, 0)))
                .Where(n => n.Ver.Major <= driverMajor)
                .OrderByDescending(n => n.Ver)
                .FirstOrDefault();
            if (cuda.Url == null) return null;
            // Only the Windows zip: the same release also has "cudart-…-bin-ubuntu-cuda-13.4-x64.tar.gz".
            var cudart = names.FirstOrDefault(n => Regex.IsMatch(n.Name, $@"^cudart-.*win-cuda-{Regex.Escape(cuda.Ver.ToString())}-x64\.zip$", RegexOptions.IgnoreCase)).Url;
            return (cuda.Url, cudart);
        }
        var pick = Candidates(variant == "vulkan" ? @"^llama-.*-bin-win-vulkan-x64\.zip$" : @"^llama-.*-bin-win-(cpu|avx2)-x64\.zip$").FirstOrDefault().Url;
        return pick == null ? null : (pick, null);
    }

    public static List<SetupStep> InstallSteps(UserSettings settings, EffectiveSettings eff, Action<string> setCurrent)
    {
        HttpClient? http = null;
        ReleaseInfo? release = null;
        string variant = "cpu";
        string? cuda = null;
        (string Zip, string? Cudart) assets = default;
        string targetDir = "";
        var files = new List<string>();

        return new List<SetupStep>
        {
            new(L.T("ai.llama.steps.detect"), async (step, ct) =>
            {
                variant = await RecommendVariantAsync(settings, ct);
                cuda = (await Gpu.NvidiaAsync(ct)).FirstOrDefault()?.Cuda;
                // The PR builds exist for CUDA only (the patch is in the CUDA backend).
                if (Source(settings) == "pr" && variant != "cuda") throw new EmberException("llamaPrCudaOnly", ("pr", PrNumber.ToString(CultureInfo.InvariantCulture)));
                step.Report(L.T("ai.llama.variant", ("variant", variant)) + (cuda != null ? $" (CUDA {cuda})" : "")
                            + (Source(settings) == "pr" ? " · " + L.T("ai.llama.sources.pr", ("pr", PrNumber.ToString(CultureInfo.InvariantCulture))) : ""));
            }),
            new(L.T("ai.llama.steps.release"), async (step, ct) =>
            {
                step.SetProgress(null);
                var (client, route) = await Net.SmartClientAsync(eff, TimeSpan.FromMinutes(30));
                http = client;
                // The "latest" release of llama.cpp can be one without binaries; the builds (b12110 …) are pre-releases.
                release = await FindAsync(http, Source(settings), variant, cuda, ct)
                          ?? throw (Source(settings) == "pr" ? new EmberException("llamaNoPrBuild", ("pr", PrNumber.ToString(CultureInfo.InvariantCulture)))
                                                              : new EmberException("llamaNoAsset", ("variant", variant)));
                assets = TryPickAssets(release.AssetUrls, variant, cuda)!.Value;
                targetDir = Path.Combine(Paths.LlamaDir, $"{InstallTag(release)}-{variant}");
                step.Report($"{release.Tag}: {Net.FileName(assets.Zip)}{(assets.Cudart != null ? " + " + Net.FileName(assets.Cudart) : "")} ({route})");
            }),
            new(L.T("ai.llama.steps.download"), async (step, ct) =>
            {
                foreach (var url in new[] { assets.Zip, assets.Cudart }.OfType<string>())
                {
                    var target = Path.Combine(Paths.Ensure(Paths.DownloadDir), Net.FileName(url));
                    await Net.DownloadAsync(http!, url, target, (done, total) =>
                    {
                        step.Report($"{Net.FileName(url)}: " + (total > 0 ? L.T("jobs.downloadProgress", ("done", Net.Mb(done)), ("total", Net.Mb(total.Value))) : Net.Mb(done)), log: false);
                        step.SetProgress(total > 0 ? 100.0 * done / total.Value : null);
                    }, ct, resume: true);
                    // GitHub publishes a SHA-256 per file; a broken or swapped download stops here.
                    if (release!.Sha256?.GetValueOrDefault(Net.FileName(url)) is { } expected)
                    {
                        var actual = await Net.Sha256Async(target, ct);
                        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                        {
                            File.Delete(target);
                            throw new EmberException("shaMismatch", ("expected", expected), ("actual", actual));
                        }
                    }
                    files.Add(target);
                }
                step.Report(string.Join(", ", files.Select(Path.GetFileName)));
            }),
            new(L.T("ai.llama.steps.extract"), async (step, ct) =>
            {
                step.SetProgress(null);
                int count = 0;
                // Unpacked next to the target first: a half-finished build never shows up as installed.
                var temp = targetDir + ".part";
                if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
                // Program and CUDA runtime go into the same folder, next to llama-server.exe.
                foreach (var f in files) count += await Task.Run(() => Zip.ExtractSafe(f, temp, ct), ct);
                // Some releases put everything into a sub folder; flatten so llama-server.exe is at the top.
                var server = Directory.EnumerateFiles(temp, "llama-server.exe", SearchOption.AllDirectories).FirstOrDefault()
                             ?? throw new EmberException("llamaNoServer");
                var serverDir = Path.GetDirectoryName(server)!;
                if (!serverDir.Equals(temp, StringComparison.OrdinalIgnoreCase))
                    foreach (var file in Directory.GetFiles(serverDir)) File.Move(file, Path.Combine(temp, Path.GetFileName(file)), overwrite: true);
                if (variant == "cuda" && !HasCudaRuntime(temp)) throw new EmberException("llamaNoCudaRuntime", ("path", targetDir));
                if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
                Directory.Move(temp, targetDir);
                setCurrent(Path.GetFileName(targetDir));
                foreach (var f in files) { try { File.Delete(f); } catch { } }
                step.Report(L.T("jobs.extracted", ("count", count), ("path", targetDir)));
            }),
            new(L.T("ai.llama.steps.devices"), async (step, ct) =>
            {
                // Like "llama-server --list-devices" in the guide: CUDA0 must show the NVIDIA card.
                var (devices, output) = await DevicesAsync(targetDir, ct);
                if (variant == "cuda" && !devices.Any(d => d.StartsWith("CUDA", StringComparison.Ordinal)))
                    throw new EmberException("llamaNoCuda", ("detail", output.Split('\n').LastOrDefault()?.Trim() ?? ""));
                step.Report(devices.Count > 0 ? string.Join(" · ", devices) : L.T("ai.llama.cpuOnly"));
            }),
            new(L.T("ai.llama.steps.cleanup"), (step, ct) =>
            {
                // keep the two newest builds of each source (rollback), delete older ones
                var old = Installed(settings).Where(i => i.Tag != "custom")
                    .GroupBy(i => IsPrBuild(i.Tag))
                    .SelectMany(g => g.OrderByDescending(i => i.Tag, StringComparer.OrdinalIgnoreCase).Skip(2))
                    .Where(i => !i.Current)
                    .ToList();
                foreach (var i in old)
                {
                    try { Directory.Delete(i.Path, recursive: true); } catch (Exception ex) { Log.Warn(ex.Message); }
                }
                step.Report(old.Count == 0 ? L.T("proxy.nothingToRemove") : L.T("jobs.deleted", ("items", string.Join(", ", old.Select(o => o.Tag)))));
                http?.Dispose();
                return Task.CompletedTask;
            }),
        };
    }

    /// <summary>
    /// The llama-server command line as in the setup guide: everything on the GPU (-ngl 99), flash
    /// attention, the profile's context and KV cache, Jinja chat template, one stream; then what the
    /// model wants (sampling, chat-template kwargs), MTP when profile and model support it, then the
    /// user's extra arguments (they win, llama.cpp takes the last value).
    /// </summary>
    internal static List<string> ServerArgs(ModelState model, LlamaProfile profile, int port, string extra)
    {
        var args = new List<string>
        {
            // A split model (…-00001-of-00002.gguf) starts from its first file; llama.cpp finds the others next to it.
            "-m", model.Path,
            "--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture),
            "--alias", model.Alias,
        };
        // Fit profiles leave the placement to llama.cpp (--fit only works while -ngl is not set).
        if (!profile.Fit) args.AddRange(new[] { "-ngl", "99" });
        args.AddRange(new[]
        {
            "-fa", "on",
            "-c", profile.Context.ToString(CultureInfo.InvariantCulture),
            "-ctk", profile.KvCache, "-ctv", profile.KvCache,
            "--jinja", "--parallel", "1",
        });
        // The vision projector: the model also reads images (screenshots, diagrams).
        if (profile.Ubatch is int ubatch) args.AddRange(new[] { "-ub", ubatch.ToString(CultureInfo.InvariantCulture) });
        if (model.MmprojPresent && model.MmprojPath != null) args.AddRange(new[] { "--mmproj", model.MmprojPath });
        args.AddRange(model.Args);
        if (profile.Mtp && model.Mtp) args.AddRange(new[] { "--spec-type", "draft-mtp", "--spec-draft-n-max", "2" });
        // A separate drafter instead of an MTP head; without its file the model runs alone, only slower.
        if (profile.Mtp && model.DrafterPresent && model.DrafterPath != null)
        {
            args.AddRange(new[] { "--spec-draft-model", model.DrafterPath, "--spec-draft-ngl", "99" });
            args.AddRange(model.DrafterArgs ?? Array.Empty<string>());
        }
        // The old default before the profiles; it would cut the context back to 8K.
        if (extra.Trim() != "-ngl 99 -c 8192") args.AddRange(SplitArgs(extra));
        return args;
    }

    /// <summary>"llama-server --list-devices": the GPUs this build can use ("CUDA0: NVIDIA …"), and its whole output.</summary>
    public static async Task<(List<string> Devices, string Output)> DevicesAsync(string dir, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync(Path.Combine(dir, "llama-server.exe"), new[] { "--list-devices" }, ct, 60, logOutput: false);
        var devices = Regex.Matches(r.Output, @"^\s*((CUDA|Vulkan)\d+):\s*(.+)$", RegexOptions.Multiline)
                           .Select(m => $"{m.Groups[1].Value}: {m.Groups[3].Value.Trim()}")
                           .ToList();
        return (devices, r.Output.Trim());
    }

    /// <summary>
    /// Before the start: with an NVIDIA card the build must see it, otherwise llama-server would
    /// quietly run on the CPU (a fifth of the speed). The log gets folder, runtime DLLs and devices.
    /// </summary>
    public static async Task CheckBeforeStartAsync(UserSettings s, CancellationToken ct)
    {
        var current = Current(s);
        var dlls = Directory.Exists(current.Path)
            ? string.Join(", ", Directory.GetFiles(current.Path, "*.dll").Select(Path.GetFileName).Where(f => Regex.IsMatch(f!, "^(cudart|cublas|ggml)", RegexOptions.IgnoreCase)))
            : "";
        var (devices, output) = await DevicesAsync(current.Path, ct);
        Log.Info(L.T("ai.server.build", ("path", current.Path), ("dlls", dlls.Length > 0 ? dlls : "–"), ("devices", devices.Count > 0 ? string.Join(" · ", devices) : "CPU")), "llama");
        if ((await Gpu.NvidiaAsync(ct)).Count > 0 && !devices.Any(d => d.StartsWith("CUDA", StringComparison.Ordinal)))
            throw new EmberException("llamaNoCudaAtStart", ("path", current.Path), ("detail", output.Split('\n').LastOrDefault()?.Trim() ?? ""));
    }

    /// <summary>The build that starts, or null when none is installed (no exception).</summary>
    public static LlamaInstall? TryCurrent(UserSettings s)
    {
        var all = Installed(s);
        return all.FirstOrDefault(i => i.Current) ?? all.FirstOrDefault(i => i.Complete) ?? all.FirstOrDefault();
    }

    static LlamaInstall Current(UserSettings s)
    {
        var all = Installed(s);
        var current = all.FirstOrDefault(i => i.Current) ?? all.FirstOrDefault(i => i.Complete) ?? all.FirstOrDefault() ?? throw new EmberException("llamaNotInstalled");
        if (!current.Complete) throw new EmberException("llamaNoCudaRuntime", ("path", current.Path));
        return current;
    }

    public static void StartServer(UserSettings s, ModelState model)
    {
        StopServer();
        var current = Current(s);
        if (!File.Exists(model.Path)) throw new EmberException("modelMissing", ("path", model.Path));
        if (current.Variant == "cuda" && !HasCudaRuntime(current.Path)) throw new EmberException("llamaNoCudaRuntime", ("path", current.Path));
        var profile = Profile(s, model);
        var psi = new ProcessStartInfo(Path.Combine(current.Path, "llama-server.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = current.Path,
        };
        foreach (var a in ServerArgs(model, profile, s.LlamaPort, s.LlamaArgs)) psi.ArgumentList.Add(a);
        Log.Debug("> llama-server " + string.Join(' ', psi.ArgumentList), "llama");

        _offloaded = _lastError = _device = null;
        _loaded = false;
        _promptTps = _genTps = null;
        _weights = new Weights();
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        void OnLine(string? line)
        {
            if (line == null) return;
            Log.Debug(line, "llama");
            if (Offloaded(line) is { } layers) _offloaded = layers;
            if (Device(line) is { } device) _device ??= device;
            if (line.Contains("model loaded", StringComparison.OrdinalIgnoreCase) || line.Contains("listening on", StringComparison.OrdinalIgnoreCase)) _loaded = true;
            if (Speed(line) is { } speed) { if (speed.Prompt) _promptTps = speed.Tps; else _genTps = speed.Tps; }
            _weights.Add(line);
            if (IsError(line)) _lastError = line.Trim();
        }
        p.OutputDataReceived += (_, e) => OnLine(e.Data);
        p.ErrorDataReceived += (_, e) => OnLine(e.Data);
        p.Exited += (_, _) => Log.Info(L.T("ai.server.stopped"), "llama");
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        _server = p;
        _serverModel = model.Name;
        _serverAlias = model.Alias;
        _serverProfile = profile.Id;
        _serverContext = profile.Context;
        Log.Info(L.T("ai.server.started", ("model", model.Name), ("port", s.LlamaPort), ("profile", profile.Id), ("context", _serverContext)), "llama");
    }

    /// <summary>The CUDA runtime (cudart64_*.dll) next to llama-server.exe; without it the CUDA build silently runs on the CPU.</summary>
    internal static bool HasCudaRuntime(string dir) =>
        Directory.Exists(dir) && Directory.EnumerateFiles(dir, "cudart64_*.dll").Any() && Directory.EnumerateFiles(dir, "cublas64_*.dll").Any();

    /// <summary>
    /// A line worth showing as "Letzte Fehlermeldung". llama.cpp marks each line with I, W or E after
    /// the time stamp. Warnings stay in the log: "common_fit_params: failed to fit params … n_gpu_layers
    /// already set by user" only says the automatic fitting stepped aside because Ember sets -ngl 99.
    /// </summary>
    internal static bool IsError(string line)
    {
        var level = Regex.Match(line, @"^\s*[\d.:]+\s+([IWED])\s");
        if (level.Success) return level.Groups[1].Value == "E";
        return line.Contains("out of memory", StringComparison.OrdinalIgnoreCase)
               || line.Contains("error:", StringComparison.OrdinalIgnoreCase)
               || (line.Contains("failed to", StringComparison.OrdinalIgnoreCase) && !line.Contains("common_fit_params", StringComparison.Ordinal));
    }

    /// <summary>"load_tensors: offloaded 65/65 layers to GPU" → "65/65".</summary>
    internal static string? Offloaded(string line)
    {
        var m = Regex.Match(line, @"offloaded (\d+)/(\d+) layers to GPU", RegexOptions.IgnoreCase);
        return m.Success ? $"{m.Groups[1].Value}/{m.Groups[2].Value}" : null;
    }

    /// <summary>
    /// "ggml_cuda_init: found 1 CUDA devices: Device 0: NVIDIA RTX PRO 5000 …", "using device CUDA0 (NVIDIA …)"
    /// or "load_tensors: CUDA0 model buffer size = 15000.00 MiB" → the GPU; the CPU backend says nothing like
    /// that. Newer llama.cpp versions word or leave out some of these lines, so the status also asks nvidia-smi.
    /// </summary>
    internal static string? Device(string line)
    {
        var m = Regex.Match(line, @"(?:Device \d+|using device (?:CUDA|Vulkan)\d+)\s*[:(]\s*([^,()]+)", RegexOptions.IgnoreCase);
        if (m.Success && !m.Groups[1].Value.Contains("CPU", StringComparison.OrdinalIgnoreCase)) return m.Groups[1].Value.Trim();
        var buffer = Regex.Match(line, @"\b((?:CUDA|Vulkan)\d+)\s+(?:model|KV|compute)\s+buffer size", RegexOptions.IgnoreCase);
        return buffer.Success ? buffer.Groups[1].Value : null;
    }

    /// <summary>
    /// The speeds from the server log: "prompt eval time = … ( … tokens per second)" is reading the
    /// prompt, "eval time = …" writing the answer.
    /// </summary>
    internal static (bool Prompt, double Tps)? Speed(string line)
    {
        var m = Regex.Match(line, @"(prompt eval|eval) time\s*=.*?([\d.]+) tokens per second", RegexOptions.IgnoreCase);
        if (!m.Success || !double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var tps)) return null;
        return (m.Groups[1].Value.StartsWith("prompt", StringComparison.OrdinalIgnoreCase), Math.Round(tps, 1));
    }

    /// <summary>
    /// "load_tensors:        CUDA0 model buffer size = 17890.12 MiB" → ("CUDA0", 17890.12). One line per
    /// buffer; a split model or a lazily read table can give several lines for the same device.
    /// </summary>
    internal static (string Buffer, double Mib)? WeightBuffer(string line)
    {
        var m = Regex.Match(line, @"\b([\w.]+)\s+model buffer size\s*=\s*([\d.]+)\s*MiB", RegexOptions.IgnoreCase);
        if (!m.Success || !double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var mib)) return null;
        return (m.Groups[1].Value, mib);
    }

    /// <summary>Where the weights went: graphics memory (CUDA0, Vulkan0, …) or system memory (CPU, CPU_Mapped, CUDA_Host).</summary>
    internal sealed class Weights
    {
        public double? Gpu { get; private set; }
        public double? Host { get; private set; }

        public void Add(string line)
        {
            if (WeightBuffer(line) is not { } b) return;
            if (Regex.IsMatch(b.Buffer, @"^(CUDA|Vulkan|ROCm|SYCL)\d+$", RegexOptions.IgnoreCase)) Gpu = Math.Round((Gpu ?? 0) + b.Mib, 1);
            else Host = Math.Round((Host ?? 0) + b.Mib, 1);
        }
    }

    public static void StopServer()
    {
        var p = _server;
        _server = null;
        if (p != null)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            p.Dispose();
        }
        // One started by Pi or the start script: Ember stops it too, so the graphics memory is free.
        using var external = LlamaLaunch.ExternalServer(null);
        if (external == null) return;
        try { external.Kill(entireProcessTree: true); } catch { }
        Log.Info(L.T("ai.server.stoppedExternal"), "llama");
    }

    /// <summary>Splits "-ngl 99 -c 8192 --alias \"my model\"" like a command line.</summary>
    internal static List<string> SplitArgs(string text)
    {
        var result = new List<string>();
        foreach (Match m in Regex.Matches(text ?? "", "\"([^\"]*)\"|(\\S+)"))
            result.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        return result;
    }
}

/// <param name="Local">A file that was already there (Path in team.json or chosen on this PC): Ember neither downloads nor deletes it.</param>
/// <param name="Mine">Added on this PC (can be removed from the list); team models cannot.</param>
/// <param name="MmprojPath">Where the vision projector is (or would be); null: the model reads text only.</param>
/// <param name="MmprojPresent">The projector file is there, so llama-server starts with --mmproj and the model sees images.</param>
/// <param name="PartPaths">The other files of a split model (…-00002-of-00002.gguf), next to Path.</param>
/// <param name="Profiles">The model's own context profiles (same ids as the built-in ones); null: the built-in ones.</param>
/// <param name="DefaultProfile">The profile it starts with until one is picked.</param>
/// <param name="Thinking">How Pi sets the reasoning effort; null: it sends none.</param>
/// <param name="DrafterPath">Where the separate draft model is (or would be); null: the model has none.</param>
/// <param name="DrafterPresent">The drafter file is there, so profiles with Mtp start with it.</param>
public sealed record ModelState(string Id, string Name, string Url, string? Note, bool Downloaded, long? Size, string Path,
                                bool Local, bool Mine, string Alias, bool Mtp, IReadOnlyList<string> Args,
                                string? MmprojPath = null, bool MmprojPresent = false, string? MmprojUrl = null,
                                IReadOnlyList<string>? PartPaths = null, IReadOnlyList<LlamaProfile>? Profiles = null,
                                string? DefaultProfile = null, PiThinking? Thinking = null,
                                string? DrafterPath = null, bool DrafterPresent = false, string? DrafterUrl = null,
                                IReadOnlyList<string>? DrafterArgs = null);

public static class Models
{
    /// <summary>
    /// The model from the setup guide: Qwen3.8-27B as Unsloth's UD-Q4_K_XL (~17.6 GB), with tool-call
    /// parsers for MCP and an MTP head. Sampling as Qwen recommends, medium reasoning effort for agents.
    /// </summary>
    public static readonly ModelEntry Qwen = new()
    {
        Id = "qwen3.8-27b",
        Name = "Qwen3.8-27B (UD-Q4_K_XL)",
        Url = "https://huggingface.co/unsloth/Qwen3.8-27B-GGUF/resolve/main/Qwen3.8-27B-UD-Q4_K_XL.gguf",
        Note = "≈ 17,6 GB · 24 GB VRAM",
        Alias = "qwen3.8-27b",
        Mtp = true,
        Args = new() { "--temp", "1.0", "--top-p", "0.95", "--top-k", "20", "--min-p", "0.0", "--chat-template-kwargs", "{\"reasoning_effort\":\"medium\"}" },
        Mmproj = "https://huggingface.co/unsloth/Qwen3.8-27B-GGUF/resolve/main/mmproj-F16.gguf",
        // Its template knows low, medium and xhigh ("high" is refused); off is enable_thinking false.
        Thinking = new(new() { ["minimal"] = null, ["low"] = "low", ["medium"] = "medium", ["high"] = "xhigh" }, EnableThinking: true),
    };

    /// <summary>
    /// Thinking Machines' Inkling 2 Mini (26.4B MoE, 3.4B active, looped layers) as ggml-org's IQ4_NL
    /// (~17.6 GB), the quant the Hugging Face launch post recommends for mainline llama.cpp (b12600 or newer;
    /// Unsloth's root files need their fork). Sampling as Thinking Machines and Unsloth give it: temperature
    /// 1.0 and nothing cut off. It always thinks and tends to loop in long reasoning while debugging, so
    /// reasoning effort low by default; Pi sets it per request and caps the thinking tokens. llama.cpp builds
    /// a relative-position bias table that grows with context times ubatch, so its profiles trade context
    /// for ubatch: 32K/512, 64K/256, 128K/128, all with q8_0 KV (~20 GB). No MTP head (its DSpark drafter is
    /// not in mainline), no vision projector yet: an mmproj*.gguf starting with the model's name next to it is taken.
    /// </summary>
    public static readonly ModelEntry Inkling = new()
    {
        Id = "inkling-2-mini",
        Name = "Inkling 2 Mini (IQ4_NL)",
        Url = "https://huggingface.co/ggml-org/Inkling-2-Mini-GGUF/resolve/main/Inkling-2-Mini-IQ4_NL.gguf",
        Note = "≈ 17,6 GB · 24 GB VRAM · llama.cpp ab b12600",
        Alias = "inkling-2-mini",
        Mtp = false,
        Profiles = new()
        {
            new LlamaProfile("standard", 32768, "q8_0", false, Ubatch: 512),
            new LlamaProfile("lang", 65536, "q8_0", false, Ubatch: 256),
            new LlamaProfile("max", 131072, "q8_0", false, Ubatch: 128),
        },
        Args = new() { "--temp", "1.0", "--top-p", "1.0", "--top-k", "0", "--min-p", "0.0", "--chat-template-kwargs", "{\"reasoning_effort\":\"low\"}" },
        // Its template knows none, low, medium, high, xhigh (and numbers); it always thinks a little.
        Thinking = new(new() { ["off"] = "none", ["minimal"] = null, ["low"] = "low", ["medium"] = "medium", ["high"] = "high", ["xhigh"] = "xhigh" }, Budget: true),
    };

    const string Qwen4Repo = "https://huggingface.co/unsloth/Qwen4-35B-A3B-GGUF/resolve/main/";

    /// <summary>
    /// Qwen4-35B-A3B (MoE: 35B parameters, 3B active per token) as Unsloth's UD-IQ4_XS, which Unsloth
    /// recommends for 24 GB GPUs. Two files: the model (~20.5 GB, on the GPU) and the n-gram table
    /// ("engram", ~11.5 GB), which llama.cpp keeps on the CPU side and, with --lazy-mode on, reads from
    /// the SSD on demand instead of holding it in RAM. The MTP head is built in. Sampling as Qwen
    /// recommends for thinking mode. The vision projector stays in system memory (--no-mmproj-offload),
    /// so it takes no VRAM from the context. SHA-256 from the Hugging Face LFS pointers.
    /// </summary>
    public static readonly ModelEntry Qwen4 = new()
    {
        Id = "qwen4-35b-a3b",
        Name = "Qwen4-35B-A3B (UD-IQ4_XS, MoE)",
        Url = Qwen4Repo + "UD-IQ4_XS/Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf",
        Sha256 = "513d029c8c267ee07c9d6742dd9958629bb73d4046604524ce3a6734b813120c",
        Parts = new()
        {
            new ModelPart
            {
                Url = Qwen4Repo + "UD-IQ4_XS/Qwen4-35B-A3B-UD-IQ4_XS-00002-of-00002.gguf",
                Sha256 = "419b93856e79a6f2338160d98d3b6b75042c57786af92c3010405b7b808dc4b4",
            },
        },
        Note = "≈ 32 GB · 24 GB VRAM + 32 GB RAM",
        Alias = "qwen4-35b-a3b",
        Mtp = true,
        Args = new()
        {
            "--load-mode", "mmap", "--lazy-mode", "on", "--no-mmproj-offload",
            "--temp", "1.0", "--top-p", "0.95", "--top-k", "20", "--min-p", "0.0",
        },
        Mmproj = Qwen4Repo + "mmproj-F16.gguf",
        Profiles = LlamaCpp.MoeProfiles.ToList(),
        DefaultProfile = "standard",
    };

    const string GlimmerRepo = "https://huggingface.co/unsloth/Muse-Glimmer-1.5-30B-GGUF/resolve/main/";

    /// <summary>
    /// Meta's Muse Glimmer 1.5 (30B dense, images, 1M context) as Unsloth's UD-Q4_K_XL (~15.7 GB): Meta's own
    /// quantization-aware INT4 weights, converted almost without loss. Sampling as Meta gives it; reasoning
    /// effort high, which Meta recommends for coding and agents (its template default is xhigh, "none" is
    /// refused). No MTP head: Meta ships a DFlash-2 drafter (~1.9 GB) that roughly doubles generation.
    /// n-max 7 is llama.cpp's documented value for DFlash2 (the drafter's block allows 15).
    /// Only 13 of 52 layers see the whole context, so q8_0 costs ~7 KiB per token: 128K and 256K with the
    /// drafter, 512K without. "max" is also the way out while llama.cpp's DFlash-2 is young (crashes on
    /// Windows/CUDA in issue #35476, broken tool calls on Metal in #35393). Needs b13580: vision came with
    /// PR #35153 (b13489), the token-aware tool-call parser with PR #35283 (b13580).
    /// </summary>
    public static readonly ModelEntry Glimmer = new()
    {
        Id = "muse-glimmer-1.5",
        Name = "Muse Glimmer 1.5 (UD-Q4_K_XL)",
        Url = GlimmerRepo + "Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf",
        Sha256 = "638bff03d01a73b9a6efb869f8044e629f42664e947d1fc41956cdc192d584fa",
        Note = "≈ 19,2 GB · 24 GB VRAM · llama.cpp ab b13580",
        Alias = "muse-glimmer-1.5",
        Mtp = false,
        Drafter = GlimmerRepo + "dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf",
        DrafterSha256 = "06617fd223cfaaa9ced6eb06d926a63e28b91f3ddfe9601de39933203f0e4be9",
        DrafterArgs = new() { "--spec-type", "draft-dflash2", "--spec-draft-n-max", "7" },
        Args = new() { "--temp", "1.0", "--top-p", "0.95", "--top-k", "64", "--min-p", "0.0", "--chat-template-kwargs", "{\"reasoning_effort\":\"high\"}" },
        Mmproj = GlimmerRepo + "mmproj-Muse-Glimmer-1.5-30B-Q4_K_M.gguf",
        Profiles = new()
        {
            new LlamaProfile("standard", 131072, "q8_0", true),
            new LlamaProfile("lang", 262144, "q8_0", true),
            new LlamaProfile("max", 524288, "q8_0", false),
        },
        DefaultProfile = "standard",
        // Its template knows only low, medium, high and xhigh, anything else is an error; it cannot stop thinking.
        Thinking = new(new() { ["off"] = null, ["minimal"] = null, ["low"] = "low", ["medium"] = "medium", ["high"] = "high", ["xhigh"] = "xhigh" }),
    };

    public static string Dir(UserSettings s) => string.IsNullOrWhiteSpace(s.ModelsDir) ? Paths.DefaultModelsDir : s.ModelsDir;

    /// <summary>Team models first, then the ones added on this PC, then the built-in ones (the same id wins in that order).</summary>
    public static List<(ModelEntry Entry, bool Mine)> All(UserSettings s, TeamConfig team) =>
        new List<ModelEntry>().Select(m => (m, false))
            .Concat(s.Models.Select(m => (m, true)))
            .Append((Qwen4, false))
            .Append((Qwen, false))
            .Append((Inkling, false))
            .Append((Glimmer, false))
            .Where(x => !string.IsNullOrWhiteSpace(x.Item1.Url) || !string.IsNullOrWhiteSpace(x.Item1.Path))
            .Select(x =>
            {
                if (string.IsNullOrWhiteSpace(x.Item1.Id)) x.Item1.Id = Net.FileName(string.IsNullOrWhiteSpace(x.Item1.Path) ? x.Item1.Url : x.Item1.Path!);
                return (Entry: x.Item1, Mine: x.Item2);
            })
            .DistinctBy(x => x.Entry.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static List<ModelState> List(UserSettings s, TeamConfig team) =>
        All(s, team).Select(x =>
        {
            var m = x.Entry;
            bool local = !string.IsNullOrWhiteSpace(m.Path);
            var path = local ? Environment.ExpandEnvironmentVariables(m.Path!.Trim().Trim('"')) : System.IO.Path.Combine(Dir(s), Net.FileName(m.Url));
            // The same file as a built-in model (picked on the PC, or listed in team.json without
            // settings): it gets that model's alias, MTP and arguments, so it runs as fast.
            var known = Known.FirstOrDefault(k => Net.FileName(k.Url).Equals(System.IO.Path.GetFileName(path), StringComparison.OrdinalIgnoreCase));
            // A split model is there when all its files are; they lie next to the first one.
            var parts = (m.Parts ?? known?.Parts ?? new List<ModelPart>())
                .Where(p => !string.IsNullOrWhiteSpace(p.Url))
                .Select(p => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path) ?? "", Net.FileName(p.Url)))
                .ToList();
            var files = parts.Prepend(path).ToList();
            var exists = files.All(File.Exists);
            var name = !string.IsNullOrWhiteSpace(m.Name) ? m.Name : known?.Name ?? System.IO.Path.GetFileNameWithoutExtension(path);
            var alias = !string.IsNullOrWhiteSpace(m.Alias) ? m.Alias! : known?.Alias ?? System.IO.Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
            var (mmproj, mmprojUrl) = MmprojFor(m.Mmproj ?? known?.Mmproj, path);
            var (drafter, drafterUrl) = DrafterFor(m.Drafter ?? known?.Drafter, path);
            var profiles = m.Profiles is { Count: > 0 } ? m.Profiles : known?.Profiles;
            return new ModelState(m.Id, name, m.Url, m.Note ?? known?.Note, exists, exists ? files.Sum(f => new FileInfo(f).Length) : null, path,
                                  local, x.Mine, alias, m.Mtp ?? known?.Mtp ?? false, m.Args ?? known?.Args ?? new List<string>(),
                                  mmproj, mmproj != null && File.Exists(mmproj), mmprojUrl,
                                  parts, profiles, m.DefaultProfile ?? known?.DefaultProfile, m.Thinking ?? known?.Thinking,
                                  drafter, drafter != null && File.Exists(drafter), drafterUrl, m.DrafterArgs ?? known?.DrafterArgs);
        })
        // One entry per file: a local pick of the downloaded Qwen file is the same model.
        .GroupBy(m => m.Path, StringComparer.OrdinalIgnoreCase)
        .Select(g => g.OrderBy(m => m.Local ? 1 : 0).First())
        .ToList();

    static IEnumerable<ModelEntry> Known => new[] { Qwen4, Qwen, Inkling, Glimmer };

    /// <summary>The built-in model with the same first file, for its projector and parts when an entry names none.</summary>
    static ModelEntry? KnownFor(ModelEntry model) =>
        Known.FirstOrDefault(k => Net.FileName(k.Url).Equals(Net.FileName(model.Url), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The vision projector for a model: a path stays as it is; a URL lands next to the model as
    /// "&lt;model&gt;.mmproj-F16.gguf" (every repo calls it "mmproj-F16.gguf", so the model name keeps them apart).
    /// Without either, an mmproj*.gguf in the model's own folder is taken: one named after the model, or a
    /// plain "mmproj….gguf". One named after another model (Qwen's next to Inkling) never is.
    /// </summary>
    internal static (string? Path, string? Url) MmprojFor(string? mmproj, string modelPath)
    {
        var dir = System.IO.Path.GetDirectoryName(modelPath) ?? "";
        var stem = System.IO.Path.GetFileNameWithoutExtension(modelPath);
        if (!string.IsNullOrWhiteSpace(mmproj))
        {
            if (Uri.TryCreate(mmproj, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                return (System.IO.Path.Combine(dir, $"{stem}.{Net.FileName(mmproj)}"), mmproj);
            return (Environment.ExpandEnvironmentVariables(mmproj.Trim().Trim('"')), null);
        }
        try
        {
            var found = Directory.Exists(dir)
                ? Directory.GetFiles(dir, "*mmproj*.gguf")
                           .Select(f => (File: f, Name: System.IO.Path.GetFileName(f)))
                           .Where(f => f.Name.StartsWith(stem, StringComparison.OrdinalIgnoreCase) || f.Name.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase))
                           .OrderByDescending(f => f.Name.StartsWith(stem, StringComparison.OrdinalIgnoreCase))
                           .Select(f => f.File)
                           .FirstOrDefault()
                : null;
            return (found, null);
        }
        catch (IOException)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// The separate draft model: a path stays as it is; a URL lands next to the model under its own name
    /// (it names the model already, and a copy downloaded by hand is found too).
    /// </summary>
    internal static (string? Path, string? Url) DrafterFor(string? drafter, string modelPath)
    {
        if (string.IsNullOrWhiteSpace(drafter)) return (null, null);
        if (Uri.TryCreate(drafter, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            return (System.IO.Path.Combine(System.IO.Path.GetDirectoryName(modelPath) ?? "", Net.FileName(drafter)), drafter);
        return (Environment.ExpandEnvironmentVariables(drafter.Trim().Trim('"')), null);
    }

    /// <summary>A GGUF file that is already on this PC or a share joins the list as it is.</summary>
    public static ModelEntry AddLocal(UserSettings s, string file)
    {
        if (!file.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) throw new EmberException("modelNotGguf", ("path", file));
        if (!File.Exists(file)) throw new EmberException("modelMissing", ("path", file));
        var entry = new ModelEntry { Id = System.IO.Path.GetFileName(file), Name = System.IO.Path.GetFileNameWithoutExtension(file), Path = file };
        s.Models.RemoveAll(m => m.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase));
        s.Models.Add(entry);
        return entry;
    }

    public static List<SetupStep> DownloadSteps(ModelEntry model, string dir, EffectiveSettings eff, ModelState? state = null)
    {
        var known = KnownFor(model);
        var target = System.IO.Path.Combine(dir, Net.FileName(model.Url));
        // The model file first, then the other files of a split model and the drafter, each with its own checksum.
        var files = new List<(string Url, string Path, string? Sha256)> { (model.Url, target, model.Sha256) };
        files.AddRange((model.Parts ?? known?.Parts ?? new List<ModelPart>())
            .Where(p => !string.IsNullOrWhiteSpace(p.Url))
            .Select(p => (p.Url, System.IO.Path.Combine(dir, Net.FileName(p.Url)), p.Sha256)));
        if (DrafterFor(model.Drafter ?? known?.Drafter, target) is { Path: { } drafterPath, Url: { } drafterUrl })
            files.Add((drafterUrl, drafterPath, model.DrafterSha256 ?? known?.DrafterSha256));
        bool haveModel = files.All(f => File.Exists(f.Path)) && state is { Downloaded: true };
        return new List<SetupStep>
        {
            new(L.T("ai.models.steps.download"), async (step, ct) =>
            {
                if (haveModel)
                {
                    step.Report(L.T("ai.models.alreadyThere", ("path", target)));
                    return;
                }
                var (http, route) = await Net.SmartClientAsync(eff, TimeSpan.FromHours(6));
                using (http)
                {
                    for (int i = 0; i < files.Count; i++)
                    {
                        var (url, path, _) = files[i];
                        var prefix = files.Count > 1 ? L.T("ai.models.part", ("n", i + 1), ("count", files.Count)) + ": " : "";
                        if (File.Exists(path))
                        {
                            step.Report(prefix + L.T("ai.models.alreadyThere", ("path", path)));
                            continue;
                        }
                        step.SetProgress(0);
                        var bytes = await Net.DownloadAsync(http, url, path, (done, total) =>
                        {
                            step.Report(prefix + (total > 0 ? L.T("jobs.downloadProgress", ("done", Net.Mb(done)), ("total", Net.Mb(total.Value))) : Net.Mb(done)), log: false);
                            step.SetProgress(total > 0 ? 100.0 * done / total.Value : null);
                        }, ct, resume: true);
                        step.Report(prefix + L.T("jobs.downloaded", ("size", Net.Mb(bytes)), ("path", path)) + $" ({route})");
                    }
                }
            }),
            new(L.T("ai.models.steps.verify"), async (step, ct) =>
            {
                step.SetProgress(null);
                foreach (var (_, path, sha) in files.Where(f => !string.IsNullOrWhiteSpace(f.Sha256)))
                {
                    var actual = await Net.Sha256Async(path, ct);
                    if (!actual.Equals(sha!.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(path);
                        throw new EmberException("shaMismatch", ("expected", sha), ("actual", actual));
                    }
                    step.Report(L.T("jobs.shaOk", ("hash", actual[..16] + "…")) + (files.Count > 1 ? $" · {System.IO.Path.GetFileName(path)}" : ""));
                }
            }, () => haveModel || !files.Any(f => !string.IsNullOrWhiteSpace(f.Sha256)) ? L.T("ai.models.noSha") : null),
            new(L.T("ai.models.steps.mmproj"), async (step, ct) =>
            {
                var (path, url) = MmprojFor(model.Mmproj ?? known?.Mmproj, target);
                if (url == null || path == null) { step.Report(L.T("ai.models.noMmproj")); return; }
                if (File.Exists(path)) { step.Report(L.T("ai.models.alreadyThere", ("path", path))); return; }
                var (http, route) = await Net.SmartClientAsync(eff, TimeSpan.FromHours(1));
                using (http)
                {
                    var bytes = await Net.DownloadAsync(http, url, path, (done, total) =>
                    {
                        step.Report(total > 0 ? L.T("jobs.downloadProgress", ("done", Net.Mb(done)), ("total", Net.Mb(total.Value))) : Net.Mb(done), log: false);
                        step.SetProgress(total > 0 ? 100.0 * done / total.Value : null);
                    }, ct, resume: true);
                    step.Report(L.T("jobs.downloaded", ("size", Net.Mb(bytes)), ("path", path)) + $" ({route})");
                }
            }),
        };
    }
}
