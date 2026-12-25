using Newtonsoft.Json.Linq;

namespace CubeNova;

/// <summary>
/// FPS Boost. The optimizations themselves live in the CubeNova Client mod (entity culling, particle limiter,
/// background FPS limiter) and in the optimized Java flags below. Nothing is downloaded any more.
/// </summary>
public static class Boost
{
    /// <summary>Tuned G1GC flags: shorter pauses, fewer stutters.</summary>
    public static readonly string[] JvmFlags =
    {
        "-XX:+UseG1GC", "-XX:+ParallelRefProcEnabled", "-XX:MaxGCPauseMillis=100",
        "-XX:+UnlockExperimentalVMOptions", "-XX:+DisableExplicitGC",
        "-XX:G1NewSizePercent=30", "-XX:G1MaxNewSizePercent=40", "-XX:G1HeapRegionSize=8M",
        "-XX:G1ReservePercent=20", "-XX:SurvivorRatio=32", "-XX:+PerfDisableSharedMem",
    };

    /// <summary>Tells the mod whether FPS Boost is switched on in the launcher settings.</summary>
    public static string ModSwitch => "-Dcubenova.boost=" + (Store.Current.FpsBoost ? "on" : "off");

    /// <summary>
    /// Older launcher versions installed Sodium, Lithium etc. into instances and remembered them in a marker file.
    /// Those files are removed here once; nothing is installed anymore.
    /// </summary>
    public static Task Apply(Instance inst, Action<string> report, CancellationToken ct)
    {
        try
        {
            string mods = Path.Combine(Paths.InstanceDir(inst.Id), "mods");
            string marker = Path.Combine(mods, ".cubenova-boost.json");
            if (!File.Exists(marker)) return Task.CompletedTask;
            var m = JObject.Parse(File.ReadAllText(marker));
            if (m["installed"] is JObject installed)
                foreach (var p in installed.Properties())
                {
                    try { File.Delete(Path.Combine(mods, (string)p.Value!)); } catch { }
                }
            File.Delete(marker);
        }
        catch { }
        return Task.CompletedTask;
    }
}
