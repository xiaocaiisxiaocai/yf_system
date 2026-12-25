using System.Diagnostics;
using System.Text;

namespace Yf.Api.Modules.SystemManagement;

internal sealed class MysqldumpProcessRunner : IMysqldumpRunner
{
    private const int MaximumErrorBytes = 16 * 1024;

    public async Task<MysqldumpResult> DumpAsync(MysqldumpRequest request, CancellationToken ct)
    {
        var info = NewStartInfo(request.Executable);
        info.ArgumentList.Add($"--host={request.Host}");
        info.ArgumentList.Add($"--port={request.Port}");
        info.ArgumentList.Add($"--user={request.User}");
        if (request.SslMode is { Length: > 0 } ssl) info.ArgumentList.Add($"--ssl-mode={ssl}");
        if (request.SslCa is { Length: > 0 } ca) info.ArgumentList.Add($"--ssl-ca={ca}");
        foreach (var flag in request.Flags) info.ArgumentList.Add(flag);
        info.ArgumentList.Add($"--result-file={request.OutputFile}");
        info.ArgumentList.Add(request.Database);
        info.Environment["MYSQL_PWD"] = request.Password;
        var (code, _, error) = await RunAsync(info, request.Timeout, ct);
        return new(code, error);
    }

    public async Task<string> VersionAsync(string executable, CancellationToken ct)
    {
        var info = NewStartInfo(executable);
        info.ArgumentList.Add("--version");
        var (code, output, error) = await RunAsync(info, TimeSpan.FromSeconds(15), ct);
        if (code != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? $"退出码 {code}" : error.Trim());
        return output.Trim();
    }

    private static ProcessStartInfo NewStartInfo(string executable) => new(executable)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardError = true,
        RedirectStandardOutput = true,
        StandardErrorEncoding = Encoding.UTF8,
        StandardOutputEncoding = Encoding.UTF8,
    };

    private static async Task<(int Code, string Output, string Error)> RunAsync(ProcessStartInfo info, TimeSpan timeout, CancellationToken ct)
    {
        using var process = new Process { StartInfo = info };
        try { process.Start(); }
        catch (Exception failure) when (failure is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        { throw new InvalidOperationException("无法启动 mysqldump，请确认已安装并填写正确的路径", failure); }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var output = ReadCappedAsync(process.StandardOutput, limit.Token);
        var errors = ReadCappedAsync(process.StandardError, limit.Token);
        try
        {
            await process.WaitForExitAsync(limit.Token);
            return (process.ExitCode, await output, await errors);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* already gone */ }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException("备份超时，已终止 mysqldump");
        }
    }

    private static async Task<string> ReadCappedAsync(StreamReader reader, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
            if (text.Length < MaximumErrorBytes) text.Append(buffer, 0, Math.Min(read, MaximumErrorBytes - text.Length));
        return text.ToString();
    }
}
