namespace Yf.Api.Modules.SystemManagement;

public sealed record DatabaseBackupSettingsResponse(
    bool Enabled, string BackupTime, string? BackupDirectory, int RetentionCount, string? MysqldumpPath);

public sealed record DatabaseBackupRunResponse(
    ulong Id, string Trigger, string Status, DateTime StartedAt, DateTime? FinishedAt,
    string? FileName, long? SizeBytes, string? Sha256, string? Error, bool FileRemoved);

public sealed record DatabaseBackupStatusResponse(
    DatabaseBackupSettingsResponse Settings, bool Running, DateTime? NextRunAt, DatabaseBackupRunResponse[] Runs);

public sealed record DatabaseBackupSettingsUpdate(
    bool Enabled, string? BackupTime, string? BackupDirectory, int RetentionCount, string? MysqldumpPath);

/// <summary>What one mysqldump invocation needs. The password travels in the child's environment, never on its command line.</summary>
public sealed record MysqldumpRequest(
    string Executable, string Host, int Port, string User, string Password, string Database, string? SslMode,
    string? SslCa, string OutputFile, IReadOnlyList<string> Flags, TimeSpan Timeout);

public sealed record MysqldumpResult(int ExitCode, string StandardError);

/// <summary>Runs the external dump tool; replaced by a fake in tests.</summary>
public interface IMysqldumpRunner
{
    Task<MysqldumpResult> DumpAsync(MysqldumpRequest request, CancellationToken ct);

    /// <summary>Returns the tool's version line; throws when it cannot be started.</summary>
    Task<string> VersionAsync(string executable, CancellationToken ct);
}
