using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Migrations;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Oem.Data;

namespace Yf.Api.Infrastructure;

/// <summary>
/// Code-first EF Core model and the sole authority for current schema evolution.
/// The stable InitialCreate migration is the empty-database baseline.
///
/// Historical migration tables and one-time migration artifacts are not entities.
/// </summary>
public sealed class YfDbContext(DbContextOptions<YfDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<Department> Departments => Set<Department>();
    public DbSet<Supplier> Suppliers => Set<Supplier>();
    public DbSet<SupplierContact> SupplierContacts => Set<SupplierContact>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<Permission> Permissions => Set<Permission>();
    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();
    public DbSet<UserRole> UserRoles => Set<UserRole>();
    public DbSet<RoleDataScope> RoleDataScopes => Set<RoleDataScope>();
    public DbSet<UserDataScope> UserDataScopes => Set<UserDataScope>();
    public DbSet<RoleDataScopeOrg> RoleDataScopeOrgs => Set<RoleDataScopeOrg>();
    public DbSet<UserDataScopeOrg> UserDataScopeOrgs => Set<UserDataScopeOrg>();
    public DbSet<UserPermissionOverride> UserPermissionOverrides => Set<UserPermissionOverride>();
    public DbSet<Announcement> Announcements => Set<Announcement>();
    public DbSet<AnnouncementAsset> AnnouncementAssets => Set<AnnouncementAsset>();
    public DbSet<AnnouncementAssetLink> AnnouncementAssetLinks => Set<AnnouncementAssetLink>();
    public DbSet<AnnouncementDepartment> AnnouncementDepartments => Set<AnnouncementDepartment>();
    public DbSet<AnnouncementCompany> AnnouncementCompanies => Set<AnnouncementCompany>();
    public DbSet<AnnouncementRead> AnnouncementReads => Set<AnnouncementRead>();

    public DbSet<ProjectRobotOwner> ProjectRobotOwners => Set<ProjectRobotOwner>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectWorkOrder> ProjectWorkOrders => Set<ProjectWorkOrder>();
    public DbSet<ProjectStatusLog> ProjectStatusLogs => Set<ProjectStatusLog>();
    public DbSet<ProjectDictionary> ProjectDictionaries => Set<ProjectDictionary>();
    public DbSet<RobotPart> RobotParts => Set<RobotPart>();
    public DbSet<ProjectCopy> ProjectCopies => Set<ProjectCopy>();
    public DbSet<ProjectCopyJob> ProjectCopyJobs => Set<ProjectCopyJob>();
    public DbSet<ProjectCopyWorkerState> ProjectCopyWorkerStates => Set<ProjectCopyWorkerState>();
    public DbSet<ProjectActivity> ProjectActivities => Set<ProjectActivity>();
    public DbSet<CollaborationRead> CollaborationReads => Set<CollaborationRead>();

    public DbSet<Message> Messages => Set<Message>();
    public DbSet<MessageRead> MessageReads => Set<MessageRead>();
    public DbSet<MessageImage> MessageImages => Set<MessageImage>();

    public DbSet<FileRecord> Files => Set<FileRecord>();
    public DbSet<FileBlob> FileBlobs => Set<FileBlob>();
    public DbSet<UploadSession> UploadSessions => Set<UploadSession>();
    public DbSet<FileCopyRef> FileCopyRefs => Set<FileCopyRef>();

    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<EmailOutbox> EmailOutbox => Set<EmailOutbox>();
    public DbSet<SystemConfig> SystemConfigs => Set<SystemConfig>();
    public DbSet<StorageLocation> StorageLocations => Set<StorageLocation>();
    public DbSet<DatabaseBackupSettings> DatabaseBackupSettings => Set<DatabaseBackupSettings>();
    public DbSet<DatabaseBackupRun> DatabaseBackupRuns => Set<DatabaseBackupRun>();

    // OEM business line (independent from the supplier collaboration tables above).
    public DbSet<OemCompany> OemCompanies => Set<OemCompany>();
    public DbSet<OemAccount> OemAccounts => Set<OemAccount>();
    public DbSet<OemCompanyContact> OemCompanyContacts => Set<OemCompanyContact>();
    public DbSet<OemInternalRecipientExclusion> OemInternalRecipientExclusions => Set<OemInternalRecipientExclusion>();
    public DbSet<OemTransferInternalRecipient> OemTransferInternalRecipients => Set<OemTransferInternalRecipient>();
    public DbSet<OemTransferOutsourceItem> OemTransferOutsourceItems => Set<OemTransferOutsourceItem>();
    public DbSet<OemRefreshToken> OemRefreshTokens => Set<OemRefreshToken>();
    public DbSet<OemRetentionTemplate> OemRetentionTemplates => Set<OemRetentionTemplate>();
    public DbSet<OemTransfer> OemTransfers => Set<OemTransfer>();
    public DbSet<OemTransferFile> OemTransferFiles => Set<OemTransferFile>();
    public DbSet<OemUploadSession> OemUploadSessions => Set<OemUploadSession>();
    public DbSet<OemFileScanJob> OemFileScanJobs => Set<OemFileScanJob>();
    public DbSet<OemFilePromotion> OemFilePromotions => Set<OemFilePromotion>();
    public DbSet<OemFlowTemplate> OemFlowTemplates => Set<OemFlowTemplate>();
    public DbSet<OemFlowTemplateScope> OemFlowTemplateScopes => Set<OemFlowTemplateScope>();
    public DbSet<OemFlowTemplateNode> OemFlowTemplateNodes => Set<OemFlowTemplateNode>();
    public DbSet<OemFlowTemplateNodeUser> OemFlowTemplateNodeUsers => Set<OemFlowTemplateNodeUser>();
    public DbSet<OemFlowInstance> OemFlowInstances => Set<OemFlowInstance>();
    public DbSet<OemFlowInstanceNode> OemFlowInstanceNodes => Set<OemFlowInstanceNode>();
    public DbSet<OemFlowTask> OemFlowTasks => Set<OemFlowTask>();
    public DbSet<OemDownloadSession> OemDownloadSessions => Set<OemDownloadSession>();
    public DbSet<OemDownloadRange> OemDownloadRanges => Set<OemDownloadRange>();
    public DbSet<OemDownloadLease> OemDownloadLeases => Set<OemDownloadLease>();
    public DbSet<OutsourceType> OutsourceTypes => Set<OutsourceType>();
    public DbSet<OutsourceTypeVendor> OutsourceTypeVendors => Set<OutsourceTypeVendor>();
    public DbSet<OutsourceTypeOwnerUser> OutsourceTypeOwnerUsers => Set<OutsourceTypeOwnerUser>();
    public DbSet<OutsourceDefaultCc> OutsourceDefaultCc => Set<OutsourceDefaultCc>();
    public DbSet<OutsourceDefaultCcModuleRow> OutsourceDefaultCcModules => Set<OutsourceDefaultCcModuleRow>();
    public DbSet<OutsourceVendorEmail> OutsourceVendorEmails => Set<OutsourceVendorEmail>();
    public DbSet<OutsourceCustomerAlias> OutsourceCustomerAliases => Set<OutsourceCustomerAlias>();
    public DbSet<OutsourceItem> OutsourceItems => Set<OutsourceItem>();
    public DbSet<OutsourceSyncState> OutsourceSyncState => Set<OutsourceSyncState>();
    public DbSet<OutsourceItemChange> OutsourceItemChanges => Set<OutsourceItemChange>();
    public DbSet<OutsourceField> OutsourceFields => Set<OutsourceField>();
    public DbSet<OutsourceFieldEditorRole> OutsourceFieldEditorRoles => Set<OutsourceFieldEditorRole>();
    public DbSet<OutsourceFieldEditorUser> OutsourceFieldEditorUsers => Set<OutsourceFieldEditorUser>();
    public DbSet<OutsourceItemValue> OutsourceItemValues => Set<OutsourceItemValue>();
    public DbSet<MesWorkOrder> MesWorkOrders => Set<MesWorkOrder>();
    public DbSet<MesWorkOrderStaging> MesWorkOrdersStaging => Set<MesWorkOrderStaging>();
    public DbSet<MesMirrorState> MesMirrorState => Set<MesMirrorState>();
    public DbSet<MesProductionTask> MesProductionTasks => Set<MesProductionTask>();
    public DbSet<MesFunctionSpecRevision> MesFunctionSpecRevisions => Set<MesFunctionSpecRevision>();
    public DbSet<MesFunctionSpec> MesFunctionSpecs => Set<MesFunctionSpec>();
    public DbSet<MesFunctionSpecFile> MesFunctionSpecFiles => Set<MesFunctionSpecFile>();
    public DbSet<OutsourceMailBatch> OutsourceMailBatches => Set<OutsourceMailBatch>();
    public DbSet<OutsourceMail> OutsourceMails => Set<OutsourceMail>();
    public DbSet<OutsourceMailRecipient> OutsourceMailRecipients => Set<OutsourceMailRecipient>();
    public DbSet<OutsourceMailItem> OutsourceMailItems => Set<OutsourceMailItem>();
    public DbSet<OutsourceVendorContactSheet> OutsourceVendorContactSheets => Set<OutsourceVendorContactSheet>();
    public DbSet<OutsourceVendorContactRow> OutsourceVendorContactRows => Set<OutsourceVendorContactRow>();
    public DbSet<OutsourceContactDepartment> OutsourceContactDepartments => Set<OutsourceContactDepartment>();
    public DbSet<OutsourceContactColumn> OutsourceContactColumns => Set<OutsourceContactColumn>();
    public DbSet<OutsourceContactCell> OutsourceContactCells => Set<OutsourceContactCell>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(YfDbContext).Assembly);

        // Repo-wide convention: every single-column primary key is the C# property
        // `Id` mapping to the snake_case column `id`. Applied once here instead of
        // repeating `.Property(x => x.Id).HasColumnName("id")` in all ~20 configs.
        // Composite-key entities (RolePermission, UserRole, MessageRead, CollaborationRead)
        // and the string-keyed ones (UploadSession.Id, SystemConfig.CfgKey) set their
        // own column names explicitly and are untouched by this loop.
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            var idProperty = entityType.FindProperty("Id");
            if (idProperty is not null && idProperty.GetColumnName() == "Id")
                idProperty.SetColumnName("id");
        }
    }
}

/// <summary>
/// Lets `dotnet ef migrations add` run without booting the full app/DI pipeline.
/// Design-time only: reads a plain connection string from YF_EF_DESIGN_CONNECTION
/// (never a business database -- point this at a disposable local database).
/// </summary>
public sealed class YfDbContextFactory : IDesignTimeDbContextFactory<YfDbContext>
{
    public YfDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("YF_EF_DESIGN_CONNECTION")
            ?? throw new InvalidOperationException("Set YF_EF_DESIGN_CONNECTION to a disposable local MySQL connection string for design-time tooling.");
        var builder = new DbContextOptionsBuilder<YfDbContext>();
        builder.UseMySql(connectionString, EfDb.ServerVersion)
            .ReplaceService<IMigrator, PreflightMySqlMigrator>()
            .AddInterceptors(UtcDatabaseSession.Instance);
        return new YfDbContext(builder.Options);
    }
}
