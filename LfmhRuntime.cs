using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LfmhUi;

internal sealed record LfmhRuntime(string File, string ArgsPrefix);

internal static class LfmhRuntimeResolver
{
    private static string? FindOnPath(string fileName)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim().Trim('"'), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    private static bool IsUsableExecutable(string file)
    {
        try
        {
            return File.Exists(file) && new FileInfo(file).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<(int ExitCode, string Output)> RunProcessAsync(string file, string arguments, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = file,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            using var p = new Process { StartInfo = psi };
            if (!p.Start()) return (-1, "");

            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await p.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (-1, "");
            }

            return (p.ExitCode, await stdout + await stderr);
        }
        catch
        {
            return (-1, "");
        }
    }

    private static async Task<bool> IsRunnableAsync(string file, string argsPrefix, CancellationToken ct)
    {
        if (!IsUsableExecutable(file)) return false;
        var result = await RunProcessAsync(file, argsPrefix + "--version", ct);
        return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Output);
    }

    // Resolves a runnable gateway: lfmh.exe (PATH, app folder, or LFMH_EXE) first,
    // otherwise a real Python interpreter that can import the lfmh package.
    // WindowsApps\python.exe is a 0-byte Store stub, so it must never be accepted.
    internal static async Task<(LfmhRuntime? Runtime, string Error)> ResolveAsync(CancellationToken ct = default)
    {
        var overrideExe = Environment.GetEnvironmentVariable("LFMH_EXE")?.Trim().Trim('"');
        if (!string.IsNullOrWhiteSpace(overrideExe))
        {
            return IsUsableExecutable(overrideExe)
                ? (new LfmhRuntime(overrideExe, ""), "")
                : (null, $"环境变量 LFMH_EXE 指向的程序不存在或为空：{overrideExe}");
        }

        var pathLfmh = FindOnPath("lfmh.exe");
        if (pathLfmh != null && IsUsableExecutable(pathLfmh))
            return (new LfmhRuntime(pathLfmh, ""), "");

        var localLfmh = Path.Combine(AppContext.BaseDirectory, "lfmh.exe");
        if (IsUsableExecutable(localLfmh))
            return (new LfmhRuntime(localLfmh, ""), "");

        var candidates = new List<(string File, string ArgsPrefix)>();
        foreach (var (name, prefix) in new[] { ("python.exe", ""), ("python3.exe", ""), ("py.exe", "-3 ") })
        {
            var candidate = FindOnPath(name);
            if (candidate != null && !candidates.Any(c => string.Equals(c.File, candidate, StringComparison.OrdinalIgnoreCase)))
                candidates.Add((candidate, prefix));
        }

        var missingLfmh = new List<string>();
        var broken = new List<string>();

        foreach (var candidate in candidates)
        {
            if (!await IsRunnableAsync(candidate.File, candidate.ArgsPrefix, ct))
            {
                broken.Add(candidate.File);
                continue;
            }

            var version = await RunProcessAsync(candidate.File, candidate.ArgsPrefix + "--version", ct);
            var module = await RunProcessAsync(candidate.File, candidate.ArgsPrefix + "-c \"import lfmh.__main__\"", ct);
            if (module.ExitCode != 0)
            {
                missingLfmh.Add($"{candidate.File}（{version.Output.Trim()}）");
                continue;
            }
            return (new LfmhRuntime(candidate.File, candidate.ArgsPrefix), "");
        }

        if (missingLfmh.Count > 0)
            return (null, "已找到可用的 Python，但没有一个能导入 lfmh 网关模块：" +
                         string.Join("；", missingLfmh) +
                         "。请安装 lfmh 网关，或把 lfmh.exe 放到 LFMH 程序目录/加入 PATH（或设置 LFMH_EXE 指向 lfmh.exe）后重试。");

        var detail = broken.Count > 0
            ? "不可用的 Python：" + string.Join("；", broken.Select(b =>
                b.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase) ? b + "（Microsoft Store 占位）" : b))
            : "未找到 lfmh.exe 或 Python";
        return (null, $"无法启动网关：{detail}。请安装 lfmh 网关并加入 PATH（或把 lfmh.exe 放到 LFMH 程序目录）、" +
                     "安装可用的 Python 3.10+，或设置 LFMH_EXE 指向 lfmh.exe。");
    }
}