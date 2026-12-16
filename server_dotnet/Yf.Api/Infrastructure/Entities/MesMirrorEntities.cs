using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Yf.Api.Infrastructure.Entities;

/// <summary>
/// One MES monitoring row mirrored into this system. The whole table is replaced after every complete fetch;
/// <see cref="RawJson"/> keeps the row exactly as MES returned it so field mappings can change without refetching.
/// </summary>
public sealed class MesWorkOrder
{
    public string WorkOrderNo { get; set; } = null!;
    public string BatchId { get; set; } = null!;
    public DateTime FetchedAt { get; set; }
    public string? CustomerName { get; set; }
    public string? DeviceModels { get; set; }
    public string RawJson { get; set; } = null!;
    /// <summary>The planned delivery date text of <see cref="RawJson"/> (empty when missing), kept by the database so the data page sorts by an index, not by parsing every row.</summary>
    public string PlanEndSort { get; set; } = null!;
}

/// <summary>Same shape as <see cref="MesWorkOrder"/>: pages are collected here and swapped in only after the whole fetch is validated.</summary>
public sealed class MesWorkOrderStaging
{
    public string WorkOrderNo { get; set; } = null!;
    public string BatchId { get; set; } = null!;
    public DateTime FetchedAt { get; set; }
    public string? CustomerName { get; set; }
    public string? DeviceModels { get; set; }
    public string RawJson { get; set; } = null!;
    /// <summary>Position in the MES answer ((page - 1) × page size + row index), so a preview lists rows as MES does.</summary>
    public int Seq { get; set; }
}

/// <summary>Single-row (<c>id=1</c>) state of the MES mirror: a database-clock lease and the outcome of the last run.</summary>
public sealed class MesMirrorState
{
    public byte Id { get; set; }
    /// <summary>Business date the scheduled run last started for; a scheduled run happens at most once a day.</summary>
    public DateOnly? ScheduledFor { get; set; }
    public DateTime? LeaseUntil { get; set; }
    public DateTime? LastStartedAt { get; set; }
    public DateTime? LastFinishedAt { get; set; }
    public DateTime? LastSuccessAt { get; set; }
    public string? LastError { get; set; }
    public string? LastTrigger { get; set; }
    /// <summary>Rows in the mirror after the last successful run; the next run must not fall far below it.</summary>
    public int LastCount { get; set; }
    /// <summary>MES address set on the settings page; empty means the configured <c>App:Ipms:MesBaseUrl</c> applies.</summary>
    public string? BaseUrl { get; set; }
    /// <summary>IPMS login account set on the settings page; empty means the configured <c>App:Ipms:MesAccount</c> applies.</summary>
    public string? Account { get; set; }
    /// <summary>IPMS password, encrypted with <see cref="SecretBox"/> (purpose <c>yf.ipms.mes.v1</c>); never returned or logged.</summary>
    public string? ProtectedPassword { get; set; }
    /// <summary>Daily fetch time ("HH:mm", UTC+8) set on the page; empty means the configured <c>App:Ipms:MesSyncTime</c>.</summary>
    public string? SyncTime { get; set; }
    /// <summary>Whether the daily fetch runs; manual fetches work either way.</summary>
    public bool ScheduleEnabled { get; set; } = true;
}

/// <summary>
/// One 研发-机构 / 研发-电控 task of IPMS 生产任务单-研发, fetched only for open outsourcing work orders. The rows of a
/// work order are replaced whenever it is fetched again.
/// </summary>
public sealed class MesProductionTask
{
    public string TaskId { get; set; } = null!;
    public string WorkOrderNo { get; set; } = null!;
    public string ProcessNode { get; set; } = null!;
    /// <summary>任务负责人.</summary>
    public string? ChargeUser { get; set; }
    /// <summary>作业事项责任人.</summary>
    public string? DetailPerson { get; set; }
    public string? SpecificationId { get; set; }
    public string? SpecificationName { get; set; }
    public string? WorkId { get; set; }
    public DateTime FetchedAt { get; set; }
}

/// <summary>
/// The 功能规范书 of one work order: what is needed to export it from IPMS, and the export once it was first opened
/// (cached under the ODM/OEMA storage root, dropped when the specification changes).
/// </summary>
public sealed class MesFunctionSpec
{
    public string WorkOrderNo { get; set; } = null!;
    public string SpecificationId { get; set; } = null!;
    public string? SpecificationName { get; set; }
    public string WorkId { get; set; } = null!;
    /// <summary>The specification header exactly as IPMS returned it; the export request is built from it.</summary>
    public string LabelJson { get; set; } = null!;
    /// <summary>Approved specifications export as PDF, others as a workbook.</summary>
    public bool Approved { get; set; }
    public string Fingerprint { get; set; } = null!;
    public DateTime FetchedAt { get; set; }
    public string? ExportPath { get; set; }
    public string? ExportFileName { get; set; }
    public long? ExportSize { get; set; }
    public DateTime? ExportCachedAt { get; set; }
}

/// <summary>One file of a 功能规范书's 附件 item; its bytes are cached under the ODM/OEMA storage root when first opened.</summary>
public sealed class MesFunctionSpecFile
{
    public ulong Id { get; set; }
    public string WorkOrderNo { get; set; } = null!;
    public int Sort { get; set; }
    public string FileName { get; set; } = null!;
    public string Url { get; set; } = null!;
    public string? CachePath { get; set; }
    public long? CacheSize { get; set; }
    public DateTime? CachedAt { get; set; }
}

public sealed class MesProductionTaskConfig : IEntityTypeConfiguration<MesProductionTask>
{
    public void Configure(EntityTypeBuilder<MesProductionTask> b)
    {
        b.ToTable("mes_production_tasks");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => x.TaskId);
        b.Property(x => x.TaskId).HasColumnName("task_id").HasMaxLength(32);
        b.Property(x => x.WorkOrderNo).HasColumnName("work_order_no").HasMaxLength(64).IsRequired();
        b.Property(x => x.ProcessNode).HasColumnName("process_node").HasMaxLength(64).IsRequired();
        b.Property(x => x.ChargeUser).HasColumnName("charge_user").HasMaxLength(64);
        b.Property(x => x.DetailPerson).HasColumnName("detail_person").HasMaxLength(64);
        b.Property(x => x.SpecificationId).HasColumnName("specification_id").HasMaxLength(32);
        b.Property(x => x.SpecificationName).HasColumnName("specification_name").HasMaxLength(256);
        b.Property(x => x.WorkId).HasColumnName("work_id").HasMaxLength(32);
        b.Property(x => x.FetchedAt).HasColumnName("fetched_at").HasColumnType("datetime(3)");
        b.HasIndex(x => x.WorkOrderNo).HasDatabaseName("idx_mes_production_tasks_work_order");
    }
}

public sealed class MesFunctionSpecRevision
{
    public ulong Id { get; set; }
    public required string WorkOrderNo { get; set; }
    public required string Fingerprint { get; set; }
    public required string Snapshot { get; set; }
    public DateTime ArchivedAt { get; set; }
}

public sealed class MesFunctionSpecRevisionConfig : IEntityTypeConfiguration<MesFunctionSpecRevision>
{
    public void Configure(EntityTypeBuilder<MesFunctionSpecRevision> b)
    {
        b.ToTable("mes_function_spec_revisions");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
        b.Property(x => x.WorkOrderNo).HasColumnName("work_order_no").HasMaxLength(64);
        b.Property(x => x.Fingerprint).HasColumnName("fingerprint").HasMaxLength(64);
        b.Property(x => x.Snapshot).HasColumnName("snapshot").HasColumnType("longtext");
        b.Property(x => x.ArchivedAt).HasColumnName("archived_at").HasColumnType("datetime(3)");
        b.HasIndex(x => new { x.WorkOrderNo, x.ArchivedAt }).HasDatabaseName("ix_spec_revisions_order_time");
    }
}

public sealed class MesFunctionSpecConfig : IEntityTypeConfiguration<MesFunctionSpec>
{
    public void Configure(EntityTypeBuilder<MesFunctionSpec> b)
    {
        b.ToTable("mes_function_specs");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => x.WorkOrderNo);
        b.Property(x => x.WorkOrderNo).HasColumnName("work_order_no").HasMaxLength(64);
        b.Property(x => x.SpecificationId).HasColumnName("specification_id").HasMaxLength(32).IsRequired();
        b.Property(x => x.SpecificationName).HasColumnName("specification_name").HasMaxLength(256);
        b.Property(x => x.WorkId).HasColumnName("work_id").HasMaxLength(32).IsRequired();
        b.Property(x => x.LabelJson).HasColumnName("label_json").HasColumnType("text").IsRequired();
        b.Property(x => x.Approved).HasColumnName("approved");
        b.Property(x => x.Fingerprint).HasColumnName("fingerprint").HasMaxLength(64).IsRequired();
        b.Property(x => x.FetchedAt).HasColumnName("fetched_at").HasColumnType("datetime(3)");
        b.Property(x => x.ExportPath).HasColumnName("export_path").HasMaxLength(256);
        b.Property(x => x.ExportFileName).HasColumnName("export_file_name").HasMaxLength(256);
        b.Property(x => x.ExportSize).HasColumnName("export_size");
        b.Property(x => x.ExportCachedAt).HasColumnName("export_cached_at").HasColumnType("datetime(3)");
    }
}

public sealed class MesFunctionSpecFileConfig : IEntityTypeConfiguration<MesFunctionSpecFile>
{
    public void Configure(EntityTypeBuilder<MesFunctionSpecFile> b)
    {
        b.ToTable("mes_function_spec_files");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
        b.Property(x => x.WorkOrderNo).HasColumnName("work_order_no").HasMaxLength(64).IsRequired();
        b.Property(x => x.Sort).HasColumnName("sort");
        b.Property(x => x.FileName).HasColumnName("file_name").HasMaxLength(256).IsRequired();
        b.Property(x => x.Url).HasColumnName("url").HasMaxLength(1024).IsRequired();
        b.Property(x => x.CachePath).HasColumnName("cache_path").HasMaxLength(256);
        b.Property(x => x.CacheSize).HasColumnName("cache_size");
        b.Property(x => x.CachedAt).HasColumnName("cached_at").HasColumnType("datetime(3)");
        b.HasIndex(x => new { x.WorkOrderNo, x.Sort }).HasDatabaseName("idx_mes_function_spec_files_work_order");
    }
}

public sealed class MesWorkOrderConfig : IEntityTypeConfiguration<MesWorkOrder>
{
    public void Configure(EntityTypeBuilder<MesWorkOrder> b)
    {
        b.ToTable("mes_work_orders");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => x.WorkOrderNo);
        b.Property(x => x.WorkOrderNo).HasColumnName("work_order_no").HasMaxLength(64);
        b.Property(x => x.BatchId).HasColumnName("batch_id").HasMaxLength(36).IsRequired();
        b.Property(x => x.FetchedAt).HasColumnName("fetched_at").HasColumnType("datetime(3)");
        b.Property(x => x.CustomerName).HasColumnName("customer_name").HasMaxLength(256);
        b.Property(x => x.DeviceModels).HasColumnName("device_models").HasMaxLength(256);
        b.Property(x => x.RawJson).HasColumnName("raw_json").HasColumnType("longtext").IsRequired();
        b.Property(x => x.PlanEndSort).HasColumnName("plan_end_sort").HasMaxLength(32).ValueGeneratedOnAddOrUpdate()
            .HasComputedColumnSql("LEFT(COALESCE(IF(JSON_TYPE(JSON_EXTRACT(raw_json,'$.planEndDate'))='NULL','',JSON_UNQUOTE(JSON_EXTRACT(raw_json,'$.planEndDate'))),''),32)", stored: true);
        b.HasIndex(x => new { x.PlanEndSort, x.WorkOrderNo }).HasDatabaseName("idx_mes_work_orders_plan_end");
    }
}

public sealed class MesWorkOrderStagingConfig : IEntityTypeConfiguration<MesWorkOrderStaging>
{
    public void Configure(EntityTypeBuilder<MesWorkOrderStaging> b)
    {
        b.ToTable("mes_work_orders_staging");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => x.WorkOrderNo);
        b.Property(x => x.Seq).HasColumnName("seq").HasDefaultValue(0);
        b.Property(x => x.WorkOrderNo).HasColumnName("work_order_no").HasMaxLength(64);
        b.Property(x => x.BatchId).HasColumnName("batch_id").HasMaxLength(36).IsRequired();
        b.Property(x => x.FetchedAt).HasColumnName("fetched_at").HasColumnType("datetime(3)");
        b.Property(x => x.CustomerName).HasColumnName("customer_name").HasMaxLength(256);
        b.Property(x => x.DeviceModels).HasColumnName("device_models").HasMaxLength(256);
        b.Property(x => x.RawJson).HasColumnName("raw_json").HasColumnType("longtext").IsRequired();
    }
}

public sealed class MesMirrorStateConfig : IEntityTypeConfiguration<MesMirrorState>
{
    public void Configure(EntityTypeBuilder<MesMirrorState> b)
    {
        b.ToTable("mes_mirror_state");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.ScheduledFor).HasColumnName("scheduled_for").HasColumnType("date");
        b.Property(x => x.LeaseUntil).HasColumnName("lease_until").HasColumnType("datetime(3)");
        b.Property(x => x.LastStartedAt).HasColumnName("last_started_at").HasColumnType("datetime(3)");
        b.Property(x => x.LastFinishedAt).HasColumnName("last_finished_at").HasColumnType("datetime(3)");
        b.Property(x => x.LastSuccessAt).HasColumnName("last_success_at").HasColumnType("datetime(3)");
        b.Property(x => x.LastError).HasColumnName("last_error").HasMaxLength(512);
        b.Property(x => x.LastTrigger).HasColumnName("last_trigger").HasMaxLength(16);
        b.Property(x => x.LastCount).HasColumnName("last_count").HasDefaultValue(0);
        b.Property(x => x.BaseUrl).HasColumnName("base_url").HasMaxLength(256);
        b.Property(x => x.Account).HasColumnName("account").HasMaxLength(128);
        b.Property(x => x.ProtectedPassword).HasColumnName("protected_password").HasMaxLength(1024);
        b.Property(x => x.SyncTime).HasColumnName("sync_time").HasMaxLength(5);
        b.Property(x => x.ScheduleEnabled).HasColumnName("schedule_enabled").HasDefaultValue(true);
    }
}
