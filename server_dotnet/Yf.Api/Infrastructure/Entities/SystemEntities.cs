using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Yf.Api.Infrastructure.Entities;

public sealed class AuditLog
{
    public ulong Id { get; set; }
    public ulong? UserId { get; set; }
    public string? EmployeeNo { get; set; }
    public string Action { get; set; } = null!;
    public string? TargetType { get; set; }
    public string? TargetId { get; set; }
    // Stored as a JSON column and kept as an already-serialized payload. Business
    // queries do not deserialize or modify individual JSON fields in the database.
    public string? Detail { get; set; }
    public string? Ip { get; set; }
    public DateTime CreatedAt { get; set; }
    // Identity realm of the actor. Null means the historical internal/supplier
    // `users` realm; `oem` rows store the OEM account id here and never in UserId.
    public string? ActorRealm { get; set; }
    public ulong? ActorAccountId { get; set; }
}

public sealed class EmailOutbox
{
    public ulong Id { get; set; }
    public string EventType { get; set; } = null!;
    public string? DedupeKey { get; set; }
    public ulong? ProjectId { get; set; }
    public ulong? RecipientUserId { get; set; }
    public string RecipientEmail { get; set; } = null!;
    public string Subject { get; set; } = null!;
    public string Body { get; set; } = null!;
    public string Status { get; set; } = null!;
    public int RetryCount { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public string? LastError { get; set; }
    public DateTime? SentAt { get; set; }
    public DateTime CreatedAt { get; set; }
    // OEM mail carries its own recipient identity; collaboration mail leaves these null.
    public string? RecipientRealm { get; set; }
    public ulong? RecipientAccountId { get; set; }
    public ulong? OemTransferId { get; set; }
    /// <summary>Delivered as a Cc of the message its To recipients (same event, same text) share; false = a To recipient.</summary>
    public bool CopyOnly { get; set; }
}

public sealed class SystemConfig
{
    public string CfgKey { get; set; } = null!;
    public string? CfgValue { get; set; }
    public string? Description { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class AuditLogConfig : IEntityTypeConfiguration<AuditLog>
{
    public void Configure(EntityTypeBuilder<AuditLog> b)
    {
        b.ToTable("audit_logs");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => x.Id);
        b.Property(x => x.UserId).HasColumnName("user_id");
        b.Property(x => x.EmployeeNo).HasColumnName("employee_no").HasMaxLength(64);
        b.Property(x => x.Action).HasColumnName("action").HasMaxLength(48).IsRequired();
        b.Property(x => x.TargetType).HasColumnName("target_type").HasMaxLength(32);
        b.Property(x => x.TargetId).HasColumnName("target_id").HasMaxLength(64);
        b.Property(x => x.Detail).HasColumnName("detail").HasColumnType("json");
        b.Property(x => x.Ip).HasColumnName("ip").HasMaxLength(64);
        b.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("datetime(3)").HasDefaultValueSql("CURRENT_TIMESTAMP(3)");
        b.HasIndex(x => x.CreatedAt).HasDatabaseName("idx_audit_time");
        b.HasIndex(x => x.UserId).HasDatabaseName("idx_audit_user");
        b.HasIndex(x => new { x.Action, x.CreatedAt, x.Id }).HasDatabaseName("idx_audit_action_time");
        b.HasIndex(x => new { x.TargetType, x.TargetId, x.Id }).HasDatabaseName("idx_audit_target");
        b.Property(x => x.ActorRealm).HasColumnName("actor_realm").HasMaxLength(16);
        b.Property(x => x.ActorAccountId).HasColumnName("actor_account_id");
        // Composite so realm-account history probes (account deletion) seek instead of scanning a realm.
        b.HasIndex(x => new { x.ActorRealm, x.ActorAccountId }).HasDatabaseName("idx_audit_actor_account");
        // Deliberately no FK on user_id: audit rows must survive account deletion/rename (employee_no is a snapshot).
    }
}

public sealed class EmailOutboxConfig : IEntityTypeConfiguration<EmailOutbox>
{
    public void Configure(EntityTypeBuilder<EmailOutbox> b)
    {
        b.ToTable("email_outbox");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => x.Id);
        b.Property(x => x.EventType).HasColumnName("event_type").HasMaxLength(32).IsRequired();
        b.Property(x => x.DedupeKey).HasColumnName("dedupe_key").HasMaxLength(128);
        b.Property(x => x.ProjectId).HasColumnName("project_id");
        b.Property(x => x.RecipientUserId).HasColumnName("recipient_user_id");
        b.Property(x => x.RecipientEmail).HasColumnName("recipient_email").HasMaxLength(128).IsRequired();
        b.Property(x => x.Subject).HasColumnName("subject").HasMaxLength(255).IsRequired();
        b.Property(x => x.Body).HasColumnName("body").HasColumnType("text").IsRequired();
        b.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).IsRequired().HasDefaultValue("PENDING");
        b.Property(x => x.RetryCount).HasColumnName("retry_count").HasDefaultValue(0);
        b.Property(x => x.NextAttemptAt).HasColumnName("next_attempt_at").HasColumnType("datetime(3)");
        b.Property(x => x.LastError).HasColumnName("last_error").HasMaxLength(1024);
        b.Property(x => x.SentAt).HasColumnName("sent_at").HasColumnType("datetime");
        b.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("datetime(3)").HasDefaultValueSql("CURRENT_TIMESTAMP(3)");
        b.HasIndex(x => x.DedupeKey).IsUnique().HasDatabaseName("uk_outbox_dedupe_key");
        b.HasIndex(x => new { x.Status, x.RetryCount }).HasDatabaseName("idx_outbox_status");
        b.HasIndex(x => new { x.Status, x.NextAttemptAt }).HasDatabaseName("idx_outbox_status_next");
        b.HasIndex(x => new { x.Status, x.CreatedAt, x.Id }).HasDatabaseName("idx_outbox_status_created");
        b.HasIndex(x => x.ProjectId).HasDatabaseName("fk_outbox_project_v2");
        b.Property(x => x.RecipientRealm).HasColumnName("recipient_realm").HasMaxLength(16);
        b.Property(x => x.RecipientAccountId).HasColumnName("recipient_account_id");
        b.Property(x => x.OemTransferId).HasColumnName("oem_transfer_id");
        b.Property(x => x.CopyOnly).HasColumnName("copy_only").HasDefaultValue(false);
        b.HasIndex(x => x.OemTransferId).HasDatabaseName("idx_outbox_oem_transfer");
        b.HasIndex(x => new { x.RecipientRealm, x.RecipientAccountId }).HasDatabaseName("idx_outbox_recipient_account");
        b.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).HasConstraintName("fk_outbox_project_v2").OnDelete(DeleteBehavior.Restrict);
        // Deliberately no FK on recipient_user_id: recipient_email is the durable snapshot used at send time.
    }
}

public sealed class SystemConfigConfig : IEntityTypeConfiguration<SystemConfig>
{
    public void Configure(EntityTypeBuilder<SystemConfig> b)
    {
        b.ToTable("system_configs");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => x.CfgKey);
        b.Property(x => x.CfgKey).HasColumnName("cfg_key").HasMaxLength(64).ValueGeneratedNever();
        b.Property(x => x.CfgValue).HasColumnName("cfg_value").HasMaxLength(2048);
        b.Property(x => x.Description).HasColumnName("description").HasMaxLength(255);
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasColumnType("datetime").HasDefaultValueSql("CURRENT_TIMESTAMP").ValueGeneratedOnAddOrUpdate();
    }
}

/// <summary>
/// Runtime storage location of one kind (COLLAB / OEM / LOG), maintained from the system settings page. Path is
/// where new content goes; during a migration PreviousPath is the old location that still serves reads until every
/// file has been copied, verified and removed from it. See 存储路径页面配置与在线迁移方案.
/// </summary>
public sealed class StorageLocation
{
    public string Kind { get; set; } = null!;
    public string Path { get; set; } = null!;
    public string? PreviousPath { get; set; }
    /// <summary>Path stored for a kind that only takes effect after a restart (first OEM path).</summary>
    public string? PendingPath { get; set; }
    public string Status { get; set; } = null!;
    public string? Phase { get; set; }
    public long TotalFiles { get; set; }
    public long TotalBytes { get; set; }
    public long CopiedFiles { get; set; }
    public long CopiedBytes { get; set; }
    public long DeletedFiles { get; set; }
    public long SkippedFiles { get; set; }
    public string? LastError { get; set; }
    public ulong? RequestedBy { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class StorageLocationConfig : IEntityTypeConfiguration<StorageLocation>
{
    public void Configure(EntityTypeBuilder<StorageLocation> b)
    {
        b.ToTable("storage_locations");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => x.Kind);
        b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(16);
        b.Property(x => x.Path).HasColumnName("path").HasMaxLength(500).IsRequired();
        b.Property(x => x.PreviousPath).HasColumnName("previous_path").HasMaxLength(500);
        b.Property(x => x.PendingPath).HasColumnName("pending_path").HasMaxLength(500);
        b.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
        b.Property(x => x.Phase).HasColumnName("phase").HasMaxLength(16);
        b.Property(x => x.TotalFiles).HasColumnName("total_files");
        b.Property(x => x.TotalBytes).HasColumnName("total_bytes");
        b.Property(x => x.CopiedFiles).HasColumnName("copied_files");
        b.Property(x => x.CopiedBytes).HasColumnName("copied_bytes");
        b.Property(x => x.DeletedFiles).HasColumnName("deleted_files");
        b.Property(x => x.SkippedFiles).HasColumnName("skipped_files");
        b.Property(x => x.LastError).HasColumnName("last_error").HasMaxLength(1000);
        b.Property(x => x.RequestedBy).HasColumnName("requested_by");
        b.Property(x => x.StartedAt).HasColumnName("started_at").HasColumnType("datetime(3)");
        b.Property(x => x.CompletedAt).HasColumnName("completed_at").HasColumnType("datetime(3)");
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasColumnType("datetime(3)");
    }
}

/// <summary>The single settings and schedule row of the in-app nightly database backup (id is always 1).</summary>
public sealed class DatabaseBackupSettings
{
    public byte Id { get; set; }
    public bool Enabled { get; set; }
    /// <summary>Daily start time in business time (UTC+8), "HH:mm".</summary>
    public string BackupTime { get; set; } = "02:00";
    public string? BackupDirectory { get; set; }
    public int RetentionCount { get; set; } = 14;
    /// <summary>Path of mysqldump; empty means "mysqldump" from the service account's PATH.</summary>
    public string? MysqldumpPath { get; set; }
    /// <summary>Business date the scheduled run last started for; a scheduled run happens at most once a day.</summary>
    public DateOnly? ScheduledFor { get; set; }
    public DateTime? LeaseUntil { get; set; }
    public DateTime UpdatedAt { get; set; }
    public ulong? UpdatedBy { get; set; }
}

/// <summary>One backup attempt (scheduled or manual); kept after rotation deletes the file.</summary>
public sealed class DatabaseBackupRun
{
    public ulong Id { get; set; }
    /// <summary>SCHEDULED or MANUAL.</summary>
    public string Trigger { get; set; } = null!;
    /// <summary>RUNNING, SUCCESS or FAILED.</summary>
    public string Status { get; set; } = null!;
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    /// <summary>Directory captured at claim time. Unknown for historical runs, which must not be rotated by path.</summary>
    public string? BackupDirectory { get; set; }
    public string? FileName { get; set; }
    public long? SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public string? Error { get; set; }
    /// <summary>Set once rotation removed the file; the record stays as history.</summary>
    public bool FileRemoved { get; set; }
    public ulong? RequestedBy { get; set; }
}

public sealed class DatabaseBackupSettingsConfig : IEntityTypeConfiguration<DatabaseBackupSettings>
{
    public void Configure(EntityTypeBuilder<DatabaseBackupSettings> builder)
    {
        builder.ToTable("database_backup_settings");
        builder.UseCollation("utf8mb4_unicode_ci");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Enabled).HasColumnName("enabled").HasDefaultValue(false);
        builder.Property(x => x.BackupTime).HasColumnName("backup_time").HasMaxLength(5).IsRequired().HasDefaultValue("02:00");
        builder.Property(x => x.BackupDirectory).HasColumnName("backup_directory").HasMaxLength(500);
        builder.Property(x => x.RetentionCount).HasColumnName("retention_count").HasDefaultValue(14);
        builder.Property(x => x.MysqldumpPath).HasColumnName("mysqldump_path").HasMaxLength(500);
        builder.Property(x => x.ScheduledFor).HasColumnName("scheduled_for").HasColumnType("date");
        builder.Property(x => x.LeaseUntil).HasColumnName("lease_until").HasColumnType("datetime(3)");
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasColumnType("datetime(3)");
        builder.Property(x => x.UpdatedBy).HasColumnName("updated_by");
    }
}

public sealed class DatabaseBackupRunConfig : IEntityTypeConfiguration<DatabaseBackupRun>
{
    public void Configure(EntityTypeBuilder<DatabaseBackupRun> builder)
    {
        builder.ToTable("database_backup_runs");
        builder.UseCollation("utf8mb4_unicode_ci");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Trigger).HasColumnName("trigger_kind").HasMaxLength(16).IsRequired();
        builder.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
        builder.Property(x => x.StartedAt).HasColumnName("started_at").HasColumnType("datetime(3)");
        builder.Property(x => x.FinishedAt).HasColumnName("finished_at").HasColumnType("datetime(3)");
        builder.Property(x => x.BackupDirectory).HasColumnName("backup_directory").HasMaxLength(500);
        builder.Property(x => x.FileName).HasColumnName("file_name").HasMaxLength(200);
        builder.Property(x => x.SizeBytes).HasColumnName("size_bytes");
        builder.Property(x => x.Sha256).HasColumnName("sha256").HasMaxLength(64);
        builder.Property(x => x.Error).HasColumnName("error").HasMaxLength(1000);
        builder.Property(x => x.FileRemoved).HasColumnName("file_removed").HasDefaultValue(false);
        builder.Property(x => x.RequestedBy).HasColumnName("requested_by");
        builder.HasIndex(x => x.StartedAt).HasDatabaseName("idx_database_backup_runs_started");
    }
}
