using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MySqlConnector;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Tests;

[Collection(ConnectionLifecycleCollectionDefinition.Name)]
public sealed class SchemaShapeTests
{
    private static readonly string[] ExpectedMigrations =
    [
        EfDatabaseLifecycle.InitialMigrationId,
        "20260918153503_AddOemPlatform",
        "20260923005853_DropOemPlatform",
        "20260923032837_FileListIndex",
        "20260923064746_UnreadWindowIndexes",
        "20260923071427_RefreshTokenExpiryIndex",
        "20260923094642_AddRobotPartCatalog",
        "20260923131700_HardenSessionsAndQueryIndexes",
        "20260923141854_AddProjectCopyJobs",
        "20260923151307_RemoveManualAuditDeletion",
        "20260924003253_AddUploadFingerprintsSharedBlobsAndIdentityRevision",
        "20260924025646_AddDictionaryAndOwnerTransferPermissions",
        "20260924062314_HardenDataIntegrityAndRetention",
        "20260924065611_NarrowIdentityRevisionTriggers",
        "20260928015854_AddProjectCopyJobRetry",
        "20260928063650_AddRefreshTokenRevokeReason",
        "20261006015013_RestoreOemPlatform",
        "20261006031500_ReplaceOemMalwareScanningWithValidation",
        "20261006032324_AddOemDirectoryDeletePermissions",
        "20261006075638_HardenOemIdentityAndIndexes",
        "20261007003436_AddOemApprovalTaskActivatedAt",
        "20261007003510_AllowMacroAndBinaryExcelUploads",
        "20261008071421_AddProjectRobotType",
        "20261008085919_SeedArmCatalogAndRobotTypes",
        "20261009074458_AddProjectRobotOwnerName",
        "20261022085527_AddMessageClientId",
        "20261030063545_AddProjectMaterialReview",
        "20261030084731_AddSupplierContactsAndSignatures",
        "20261031120322_RetireAcceptanceWorkflow",
        "20261031125128_AddProjectNotificationsAndDueReminders",
        "20261031152544_AddStorageLocations",
        "20261101004904_AddProjectMaterialRound",
        "20261101120851_AddOemCompanyContacts",
        "20261102012333_RemoveOemCompanyPrimaryContact",
        "20261105082534_MergeOemLeaderApproverSources",
        "20261105091038_AllowCadExportUploads",
        "20261105102815_RenameOemLabelsToOdmOema",
        "20261109135314_RemoveProjectGroups",
        "20261110072141_AddOutsourceSettings",
        "20261110101732_AddOutsourceItems",
        "20261110105542_AddOutsourceSyncState",
        "20261110112602_AddOutsourceItemChanges",
        "20261110153153_AddOutsourceMails",
        "20261112031508_AddOemInboundRecipients",
        "20261112040247_AddOemTransferSigner",
        "20261112080731_DropOemCompanyRecipientExclusions",
        "20261113062752_AddMesMirror",
        "20261113071436_AddMesMirrorBaseUrl",
        "20261113083946_RemoveOemArchiveLimitSettings",
        "20261113091750_AddIpmsConnectionSettings",
        "20261113095243_AddIpmsScheduleSwitches",
        "20261113102738_AddMesStagingOrder",
        "20261116061057_AddOutsourceSerialNo",
        "20261116062337_AddMesPlanEndSort",
        "20261116103111_AddEmailOutboxCopyOnly",
        "20261117021148_AddOutsourceItemModifiedBy",
        "20261117031058_UseOemCompaniesAsOutsourceVendors",
        "20261117064432_AddOutsourceCustomerAliases",
        "20261118025341_AddDataScopesAndCrudPermissions",
        "20261119021026_AddOutsourceFieldSettings",
        "20261119030241_AddOutsourceFieldEditorUsers",
        "20261119030550_SplitOutsourceSendPermission",
        "20261119060000_SimplifyOutsourcePermissions",
        "20261120064823_AddOutsourceDateImportPermission",
        "20261120065922_StopInternalRobotVEditing",
        "20261120071443_AddOutsourceVendorEmails",
        "20261124003700_CorrectOutsourceDueDatesFromCustomerDate",
        "20261124010000_AddOutsourceElectricalHandoff",
        "20261124032519_RenameOutsourceMechanicalSupervisor",
        "20261124055650_MarkLegacyOutsourceSupervisorBaseline",
        "20261124060404_RenameOutsourceSupervisorKey",
        "20261124075430_RestoreOutsourceSectionLabel",
        "20261124083731_AddOutsourceTransferLink",
        "20261124093646_AddOutsourceFilesField",
        "20261125015533_AddOutsourceTypeElectricalHandoff",
        "20261125030000_RenameOutsourceHandoffLabel",
        "20261125140406_WidenOutsourceMailRecipientEmail",
        "20261126031537_AddAccountNetworkScope",
        "20261128074749_AddAnnouncements",
        "20261128092337_AddAnnouncementRichContent",
        "20261128114631_AddOutsourceContacts",
        "20261129120000_SplitOutsourceItemPermissions",
        "20261202090221_AddOemTransferOutsourceItems",
        "20261202110701_AddVendorContactSheets",
        "20261203001019_AddContactSheetHeaderNoteAndMerge",
        "20261203025004_RemoveContactPeopleMaster",
        "20261203031923_AddContactRowVendorProject",
        "20261203033724_AddContactSheetVendorHeaderNote",
        "20261203053807_MoveContactHandoffToRows",
        "20261203061820_MoveElectricalHandoffSwitchToVendors",
        "20261203071504_MoveElectricalHandoffColumnAfterVendor",
        "20261204004806_AddContactSheetDepartments",
        "20261206090000_BackfillImportedDueDateHistory",
        "20261207053908_AddOutsourceNotifyOnChangeAndImportHistory",
        "20261208005853_RenameDefaultInternalContactTitles",
        "20261208040933_LinkContactDepartmentsToOrganizations",
        "20261208060149_AddOutsourceIpmsDueDate",
        "20261208072819_AddDatabaseBackup",
        "20261209010000_AlignOutsourceLatestDueDateToIpms",
        "20261209020000_AddOutsourceTypeOwners",
        "20261211073059_AddOemCompanySortNo",
        "20261214005249_ReorganizePermissionCatalog",
        "20261214013854_AddUserPermissionOverrides",
        "20261214014611_AddDataScopeOrgs",
        "20261214070503_SplitIpmsViewPermission",
        "20261214082707_SplitManagementActions",
        "20261215035535_TrackDatabaseBackupDirectory",
        "20261215080000_RetireOutsourceCompletePermission",
        "20261215115344_AddContactCellMergeLeft",
        "20261215160031_AddOutsourceProductionTasksAndFunctionSpecs",
        "20261216020254_ArchiveFunctionSpecsAndQueueImports",
        "20261216024909_StoreOutsourceSyncReport",
        "20261216030317_QueueManualOutsourceSync",
        "20261216090000_SplitPermissionBoundaries",
        "20261216090100_AddOutsourceVendorScopes",
        "20261216090200_AddOutsourceSyncView",
        "20261217083845_AddOutsourceTypeVendorSpecVisibility",
        "20261218043000_AddSpecDownloadsAndLogs",
        "20261218090000_MergeOutsourceRecipientsIntoContacts",
        "20261218120000_AddOutsourceRevertToSent",
        "20261219111849_AddRequirementStartAndTransferListing",
        "20261219120902_AddOutsourceMailContentRetention",
    ];

    [Fact]
    public async Task RobotPartCatalogEmbeddedSnapshotIsCompleteAndPinned()
    {
        var assembly = typeof(AppDb).Assembly;
        var resourceName = Assert.Single(assembly.GetManifestResourceNames(),
            name => name.EndsWith("robot-parts-20260923.json", StringComparison.Ordinal));
        await using var resource = assembly.GetManifestResourceStream(resourceName);
        Assert.NotNull(resource);
        using var buffer = new MemoryStream();
        await resource.CopyToAsync(buffer, TestContext.Current.CancellationToken);
        var bytes = buffer.ToArray();

        // Pin the committed LF bytes required by .gitattributes, not a historical CRLF checkout.
        Assert.Equal("619ddd881df93162ea679942e3879b3b8672d3dcfa8ce4840bfcb656d8f23ccd",
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        using var document = JsonDocument.Parse(bytes);
        Assert.Equal("aa2256021de680a4b03c8bff32d9df2684ef56d5b47efadb86c47583429b11ab",
            document.RootElement.GetProperty("source").GetProperty("sha256").GetString());
        var parts = document.RootElement.GetProperty("parts").EnumerateArray().ToArray();
        Assert.Equal(27, parts.Length);
        Assert.Equal(7, parts.Select(part => part.GetProperty("supplierName").GetString())
            .Distinct(StringComparer.Ordinal).Count());
        Assert.All(parts, part =>
        {
            Assert.False(string.IsNullOrWhiteSpace(part.GetProperty("supplierName").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(part.GetProperty("partNumber").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(part.GetProperty("model").GetString()));
            Assert.True(part.GetProperty("sourceRow").GetInt32() > 1);
        });
    }

    [Fact]
    public async Task ArmCatalogEmbeddedSnapshotIsCompleteAndPinned()
    {
        var assembly = typeof(AppDb).Assembly;
        var resourceName = Assert.Single(assembly.GetManifestResourceNames(),
            name => name.EndsWith("robot-catalog-20261008.json", StringComparison.Ordinal));
        await using var resource = assembly.GetManifestResourceStream(resourceName);
        Assert.NotNull(resource);
        using var buffer = new MemoryStream();
        await resource.CopyToAsync(buffer, TestContext.Current.CancellationToken);
        var bytes = buffer.ToArray();

        // The migration SQL is a frozen copy of these bytes; changing the JSON needs a new migration.
        Assert.Equal("9232f2c6c80c403dd4b91e5f0c023b138decacbb6f524d8c7cfa7575a684e53b",
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        using var document = JsonDocument.Parse(bytes);
        Assert.Equal("d4592ee72ba6c45023caff0f26a7adbed2685e8c3ddd37b7fac843165c90aafe",
            document.RootElement.GetProperty("source").GetProperty("sha256").GetString());
        var parts = document.RootElement.GetProperty("parts").EnumerateArray().ToArray();
        Assert.Equal(16, parts.Length);
        Assert.Equal(5, parts.Select(part => part.GetProperty("supplierName").GetString())
            .Distinct(StringComparer.Ordinal).Count());
        Assert.All(parts, part => Assert.Equal(part.GetProperty("partNumber").GetString()!.Trim(),
            part.GetProperty("partNumber").GetString()));
        Assert.Equal(14, document.RootElement.GetProperty("source").GetProperty("excludedPartNumbers").GetArrayLength());
        Assert.Equal(["C-TGP251730", "C-TER151430MI", "C-TER20B1760HI"], document.RootElement
            .GetProperty("removedSixAxisParts").EnumerateArray()
            .Select(part => part.GetProperty("partNumber").GetString()).ToArray());
        Assert.Equal(["六轴", "三轴", "四轴", "SCARA四轴", "蜘蛛手"], document.RootElement.GetProperty("robotTypes")
            .EnumerateArray().Select(type => type.GetProperty("name").GetString()).ToArray());

        var catalog = RobotPartCatalogSeed.Load();
        Assert.Equal(RobotPartCatalogSeed.PartCount, catalog.Parts.Length);
        Assert.Equal(RobotPartCatalogSeed.RobotTypeCount, catalog.RobotTypes.Length);
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingDatabaseWarnsAboutBootstrapSecretWithoutPrintingIt(bool autoInitialize)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaDatabaseScope.CreateOrSkipAsync("bootstrap_warning", ct);
        await database.InitializeWithMigrationsAsync(ct);
        database.Options.AutoInitializeDatabase = autoInitialize;
        database.Options.BootstrapPassword = "PrivateBootstrap#42";
        var original = Console.Error;
        using var captured = new StringWriter();
        try
        {
            Console.SetError(captured);
            await EfDatabaseLifecycle.PrepareStartupAsync(database.Options, ct);
            Assert.Contains("WARNING", captured.ToString());
            Assert.Contains("App:BootstrapPassword", captured.ToString());
            Assert.DoesNotContain(database.Options.BootstrapPassword, captured.ToString());
            captured.GetStringBuilder().Clear();
            database.Options.BootstrapPassword = "";
            await EfDatabaseLifecycle.PrepareStartupAsync(database.Options, ct);
            Assert.Empty(captured.ToString());
        }
        finally { Console.SetError(original); }
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstStartupInitializesMissingOrEmptyDatabaseOnce(bool createDatabase)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaDatabaseScope.CreateOrSkipAsync("auto_init", ct, createDatabase: createDatabase);
        database.Options.AutoInitializeDatabase = true;
        database.Options.BootstrapPassword = "FirstStart#2026";
        var cs = new MySqlConnectionStringBuilder(database.Options.ConnectionString) { MaximumPoolSize = 5 };
        database.Options.ConnectionString = cs.ConnectionString;
        await Task.WhenAll(EfDatabaseLifecycle.PrepareStartupAsync(database.Options, ct),
            EfDatabaseLifecycle.PrepareStartupAsync(database.Options, ct));
        await using var conn = await database.Database.OpenAsync(ct);
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM users"));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT must_change_password FROM users WHERE employee_no='admin'"));
        var hash = await conn.ExecuteScalarAsync<string>("SELECT password_hash FROM users WHERE employee_no='admin'");
        Assert.True(await Yf.Api.Modules.Identity.PasswordService.VerifyAsync("FirstStart#2026", hash!, ct));
        await conn.ExecuteAsync("UPDATE users SET real_name='RestartSentinel', must_change_password=0 WHERE employee_no='admin'");
        database.Options.BootstrapPassword = ""; // Existing installs no longer require bootstrap credentials.
        await EfDatabaseLifecycle.PrepareStartupAsync(database.Options, ct);
        Assert.Equal(hash, await conn.ExecuteScalarAsync<string>("SELECT password_hash FROM users WHERE employee_no='admin'"));
        Assert.Equal("RestartSentinel", await conn.ExecuteScalarAsync<string>("SELECT real_name FROM users WHERE employee_no='admin'"));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT must_change_password FROM users WHERE employee_no='admin'"));
        Assert.Equal(ExpectedMigrations.Length,
            await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM __EFMigrationsHistory"));
    }

    [Fact(Timeout = 120_000)]
    public async Task AutomaticStartupRefusesUnmanagedAndPendingMigrationWithoutChangingData()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaDatabaseScope.CreateOrSkipAsync("auto_refuse", ct);
        database.Options.AutoInitializeDatabase = true;
        database.Options.BootstrapPassword = "FirstStart#2026";
        await database.ExecuteAsync("CREATE TABLE sentinel(id INT PRIMARY KEY); INSERT INTO sentinel VALUES (17)", ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => EfDatabaseLifecycle.PrepareStartupAsync(database.Options, ct));
        await using (var conn = await database.Database.OpenAsync(ct))
        {
            Assert.Equal(17, await conn.ExecuteScalarAsync<int>("SELECT id FROM sentinel"));
            Assert.False(await TableExistsAsync(conn, "__EFMigrationsHistory", ct));
        }
        await database.ExecuteAsync("DROP TABLE sentinel", ct);
        await using (var db = await EfTestSupport.DbContextFactory(database.Options).CreateDbContextAsync(ct))
            await db.GetService<IMigrator>().MigrateAsync("20260918153503_AddOemPlatform", ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => EfDatabaseLifecycle.PrepareStartupAsync(database.Options, ct));
        await using var after = await database.Database.OpenAsync(ct);
        Assert.True(await TableExistsAsync(after, "oem_transfers", ct));
        Assert.Equal(2, await after.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM __EFMigrationsHistory"));
    }

    [Fact(Timeout = 120_000)]
    public async Task DisabledInitializationOrInvalidPasswordDoesNotCreateDatabase()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaDatabaseScope.CreateOrSkipAsync("auto_disabled", ct, createDatabase: false);
        var missing = await Assert.ThrowsAsync<MySqlException>(() => EfDatabaseLifecycle.PrepareStartupAsync(database.Options, ct));
        Assert.Equal(1049, missing.Number);
        database.Options.AutoInitializeDatabase = true;
        database.Options.BootstrapPassword = "bad";
        await Assert.ThrowsAsync<ApiException>(() => EfDatabaseLifecycle.PrepareStartupAsync(database.Options, ct));
        missing = await Assert.ThrowsAsync<MySqlException>(async () => { await using var conn = await database.Database.OpenAsync(ct); });
        Assert.Equal(1049, missing.Number);
    }

    [Fact(Timeout = 120_000)]
    public async Task DropMigrationRemovesOnlyOemSharedRowsAndCanRestoreHistoricalSchema()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaDatabaseScope.CreateOrSkipAsync("ef_drop_oem", ct);
        await using var context = await EfTestSupport.DbContextFactory(database.Options).CreateDbContextAsync(ct);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20260918153503_AddOemPlatform", ct);
        await database.ExecuteAsync("""
            INSERT INTO audit_logs(employee_no,action,target_type,target_id,detail,ip,created_at,actor_realm,actor_account_id)
            VALUES
              ('internal-user','PROJECT_CREATE','project','1',NULL,NULL,UTC_TIMESTAMP(6),NULL,NULL),
              ('oem-user','OEM_TRANSFER_CREATE','oem_transfer','1',NULL,NULL,UTC_TIMESTAMP(6),'oem',1);
            INSERT INTO email_outbox(event_type,dedupe_key,project_id,recipient_user_id,recipient_email,subject,body,status,retry_count,next_attempt_at,last_error,sent_at,created_at,recipient_realm,recipient_account_id,oem_transfer_id)
            VALUES
              ('PROJECT_SUBMITTED','normal-mail',NULL,NULL,'normal@example.invalid','normal','normal','PENDING',0,NULL,NULL,NULL,UTC_TIMESTAMP(6),NULL,NULL,NULL),
              ('OEM_TRANSFER_RELEASED','oem-mail',NULL,NULL,'oem@example.invalid','oem','oem','PENDING',0,NULL,NULL,NULL,UTC_TIMESTAMP(6),'oem',1,1);
            """, ct);

        await migrator.MigrateAsync("20260923005853_DropOemPlatform", ct);
        await using (var connection = await database.Database.OpenAsync(ct))
        {
            Assert.Equal(1, await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM audit_logs"));
            Assert.Equal("PROJECT_CREATE", await connection.ExecuteScalarAsync<string>("SELECT action FROM audit_logs"));
            Assert.Equal(1, await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM email_outbox"));
            Assert.Equal("PROJECT_SUBMITTED", await connection.ExecuteScalarAsync<string>("SELECT event_type FROM email_outbox"));
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM permissions WHERE code='oem' OR code LIKE 'oem:%' OR code='dept:leader_manage'"));
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM system_configs WHERE cfg_key LIKE 'oem.%'"));
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name LIKE 'oem\\_%'"));
        }

        await migrator.MigrateAsync("20260918153503_AddOemPlatform", ct);
        await using var restored = await database.Database.OpenAsync(ct);
        Assert.True(await TableExistsAsync(restored, "oem_transfers", ct));
        Assert.Equal(14, await restored.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM permissions WHERE code='oem' OR code LIKE 'oem:%' OR code='dept:leader_manage'"));
        Assert.Equal(30, await restored.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM system_configs WHERE cfg_key LIKE 'oem.%'"));
    }

    [Fact(Timeout = 120_000)]
    public async Task RestoreOemPlatformPreservesReusedHistoricalPermissionIds()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaDatabaseScope.CreateOrSkipAsync("restore_oem_permission_ids", ct);
        await using var context = await EfTestSupport.DbContextFactory(database.Options).CreateDbContextAsync(ct);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20260928063650_AddRefreshTokenRevokeReason", ct);
        await database.ExecuteAsync("""
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at)
            VALUES(1,'系统管理员',1,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO permissions(id,code,name,type,parent_id,sort_no) VALUES
              (1,'dashboard','工作台','MENU',NULL,0),
              (5,'org:dept','组织架构','MENU',NULL,4);
            INSERT INTO permissions(id,code,name,type,parent_id,sort_no) VALUES
              (100,'custom:slot100','自定义权限 100','ACTION',NULL,100),
              (101,'custom:slot101','自定义权限 101','ACTION',NULL,101),
              (102,'custom:slot102','自定义权限 102','ACTION',NULL,102),
              (103,'custom:slot103','自定义权限 103','ACTION',NULL,103),
              (104,'custom:slot104','自定义权限 104','ACTION',NULL,104),
              (105,'custom:slot105','自定义权限 105','ACTION',NULL,105),
              (106,'custom:slot106','自定义权限 106','ACTION',NULL,106),
              (107,'custom:slot107','自定义权限 107','ACTION',NULL,107),
              (108,'custom:slot108','自定义权限 108','ACTION',NULL,108),
              (109,'custom:slot109','自定义权限 109','ACTION',NULL,109),
              (110,'custom:slot110','自定义权限 110','ACTION',NULL,110),
              (111,'custom:slot111','自定义权限 111','ACTION',NULL,111),
              (112,'custom:slot112','自定义权限 112','ACTION',NULL,112),
              (113,'custom:slot113','自定义权限 113','ACTION',NULL,113);
            """, ct);

        await migrator.MigrateAsync("20261006015013_RestoreOemPlatform", ct);

        await using var conn = await database.Database.OpenAsync(ct);
        Assert.Equal(14, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM permissions WHERE id BETWEEN 100 AND 113 AND code LIKE 'custom:slot%'"));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM permissions WHERE id BETWEEN 100 AND 113 AND (code='oem' OR code LIKE 'oem:%' OR code='dept:leader_manage')"));
        Assert.Equal(14, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM permissions WHERE code='oem' OR code LIKE 'oem:%' OR code='dept:leader_manage'"));
        Assert.Equal(14, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM role_permissions WHERE role_id=1"));
        Assert.Equal(12, await conn.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM permissions child
            INNER JOIN permissions parent ON parent.id=child.parent_id
            WHERE child.code LIKE 'oem:%' AND parent.code='oem'
            """));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM permissions child
            INNER JOIN permissions parent ON parent.id=child.parent_id
            WHERE child.code='dept:leader_manage' AND parent.code='org:dept'
            """));
        Assert.Equal(30, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM system_configs WHERE cfg_key LIKE 'oem.%'"));
        Assert.Equal(19, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name LIKE 'oem\\_%'"));
    }

    [Fact(Timeout = 120_000)]
    public async Task EmptyDatabaseInitializationUsesEfHistoryAndAdminOnlySeeds()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaDatabaseScope.CreateOrSkipAsync("ef_empty_init", ct);
        await database.InitializeWithMigrationsAsync(ct);
        await using (var conn = await database.Database.OpenAsync(ct))
        {
            Assert.Equal(ExpectedMigrations,
                (await conn.QueryAsync<string>("SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId")).ToArray());
            Assert.False(await TableExistsAsync(conn, "yf_schema_migrations", ct));
            Assert.False(await TableExistsAsync(conn, "seaql_migrations", ct));
            Assert.Equal("admin", await conn.ExecuteScalarAsync<string>("SELECT employee_no FROM users"));
            Assert.Equal("系统管理员", await conn.ExecuteScalarAsync<string>("SELECT name FROM roles"));
            Assert.Equal(136, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM permissions"));
            Assert.Equal(126, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM role_permissions"));
            Assert.Equal(4, await conn.ExecuteScalarAsync<int>("""
                SELECT COUNT(*) FROM permissions action JOIN permissions parent ON parent.id=action.parent_id
                JOIN role_permissions rp ON rp.permission_id=action.id JOIN roles r ON r.id=rp.role_id
                WHERE action.code IN ('outsource:view','outsource:export','outsource:import','outsource:delete')
                  AND parent.code='outsource' AND action.type='ACTION' AND r.is_built_in=1 AND r.name='系统管理员'
                """));
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("""
                SELECT COUNT(*) FROM permissions p JOIN permissions parent ON parent.id=p.parent_id
                JOIN role_permissions grant_row ON grant_row.permission_id=p.id
                JOIN roles r ON grant_row.role_id=r.id
                WHERE parent.code='outsource' AND p.type='ACTION' AND r.is_built_in=1 AND r.name='系统管理员'
                  AND p.code IN ('outsource:contact_manage','outsource:contact_settings')
                """));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outsource_vendor_contact_rows"));
            Assert.Equal(4, await conn.ExecuteScalarAsync<int>("""
                SELECT COUNT(*) FROM permissions p JOIN permissions parent ON parent.id=p.parent_id
                JOIN role_permissions grant_row ON grant_row.permission_id=p.id
                JOIN roles r ON grant_row.role_id=r.id
                WHERE parent.code='announcement' AND p.type='ACTION' AND r.is_built_in=1 AND r.name='系统管理员'
                  AND p.code IN ('announcement:publish','announcement:withdraw','announcement:pin','announcement:reads')
                """));
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("""
                SELECT COUNT(*) FROM permissions p JOIN permissions parent ON parent.id=p.parent_id
                JOIN role_permissions rp ON rp.permission_id=p.id JOIN roles r ON r.id=rp.role_id
                WHERE p.code='outsource:file_view' AND p.name='外协档案' AND p.type='ACTION' AND parent.code='outsource'
                  AND r.is_built_in=1 AND r.name='系统管理员'
                """));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM permissions WHERE code='project:view_all'"));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM permissions WHERE code IN ('project:submit','project:confirm','project:withdraw')"));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM permissions WHERE code='log:delete'"));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM permissions WHERE id BETWEEN 100 AND 113"));
            Assert.Equal(32, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM permissions WHERE code='oem' OR code LIKE 'oem:%' OR code='dept:leader_manage'"));
            Assert.Equal(46, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM system_configs"));
            Assert.Equal(24, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM system_configs WHERE cfg_key LIKE 'oem.%'"));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM system_configs WHERE cfg_key LIKE 'oem.scan.%'"));
            // 20 + the notification-list removals and per-transfer chosen recipients (AddOemInboundRecipients) + transfer work-order links.
            Assert.Equal(23, await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name LIKE 'oem\\_%'"));
            Assert.Equal(6, await conn.ExecuteScalarAsync<int>(
                """
                SELECT COUNT(*) FROM information_schema.columns
                WHERE table_schema=DATABASE() AND (
                    (table_name='email_outbox' AND column_name IN ('oem_transfer_id','recipient_realm','recipient_account_id'))
                    OR (table_name='audit_logs' AND column_name IN ('actor_realm','actor_account_id'))
                    OR (table_name='departments' AND column_name='leader_account_id'))
                """));
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM oem_flow_templates WHERE id=1 AND is_default=1"));
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM oem_flow_template_nodes WHERE template_id=1 AND approver_source='DIRECT_LEADER'"));
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM oem_flow_template_nodes WHERE template_id=1"));
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM oem_retention_templates WHERE id=1 AND mode='KEEP'"));
            Assert.Equal("NO", await conn.ExecuteScalarAsync<string>("""
                SELECT is_nullable FROM information_schema.columns
                WHERE table_schema=DATABASE() AND table_name='oem_refresh_tokens' AND column_name='session_expires_at'
                """));
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("""
                SELECT COUNT(*) FROM information_schema.statistics
                WHERE table_schema=DATABASE() AND table_name='oem_refresh_tokens'
                  AND index_name='idx_oem_refresh_tokens_session_expires' AND column_name='session_expires_at'
                """));
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("""
                SELECT COUNT(*) FROM information_schema.columns
                WHERE table_schema=DATABASE() AND table_name='oem_refresh_tokens' AND column_name='revoke_reason' AND is_nullable='YES'
                """));
            Assert.Equal(8, await conn.ExecuteScalarAsync<int>("""
                SELECT COUNT(DISTINCT table_name, index_name) FROM information_schema.statistics
                WHERE table_schema=DATABASE() AND index_name IN (
                    'idx_oem_transfer_files_oem_uploader','idx_oem_transfer_files_internal_uploader',
                    'idx_oem_transfer_files_first_recipient','idx_oem_transfers_closed_by','idx_oem_upload_sessions_uploader',
                    'idx_outbox_recipient_account','idx_audit_actor_account','idx_oem_flow_templates_default')
                """));
            Assert.Equal(3, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM project_dictionaries WHERE type='PRIORITY'"));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM project_dictionaries WHERE type IN ('ROBOT_VENDOR','ROBOT_MODEL')"));
            Assert.Equal(6, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM suppliers"));
            Assert.Equal(40, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM robot_parts"));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM suppliers WHERE BINARY name IN (BINARY '安川', BINARY '埃斯顿', BINARY '愛普生', BINARY '阿童木')"));
            Assert.Equal(15, await conn.ExecuteScalarAsync<int>("""
                SELECT COUNT(*) FROM robot_parts rp
                INNER JOIN suppliers s ON s.id=rp.supplier_id
                WHERE BINARY s.name=BINARY '珞石'
                """));
            Assert.Equal(["六轴", "三轴", "四轴", "SCARA四轴", "蜘蛛手"], (await conn.QueryAsync<string>(
                "SELECT name FROM project_dictionaries WHERE type='ROBOT_TYPE' AND status='ACTIVE' ORDER BY sort_no,id")).ToArray());
        }
        await SchemaBootstrap.ValidateAsync(database.Database, ct);
    }

    [Fact(Timeout = 120_000)]
    public async Task ArmCatalogUpgradeRetiresCrossedOutPartsAndKeepsAdministratorData()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaDatabaseScope.CreateOrSkipAsync("arm_catalog_upgrade", ct);
        await using var context = await EfTestSupport.DbContextFactory(database.Options).CreateDbContextAsync(ct);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261008071421_AddProjectRobotType", ct);
        // A project already uses 埃斯顿's crossed-out part; 安川's part is unused. An administrator had already
        // created 翼菲 (disabled) and a disabled 六轴 type.
        await database.ExecuteAsync("""
            INSERT INTO suppliers(id,name,status,created_at,updated_at)
            VALUES(8201,'翼菲','DISABLED','2026-01-01 00:00:00','2026-01-01 00:00:00');
            INSERT INTO project_dictionaries(id,type,name,parent_id,sort_no,status)
            VALUES(8202,'ROBOT_TYPE','六轴',NULL,9,'DISABLED');
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,department_id,status,must_change_password,failed_login_attempts,created_at,updated_at)
            VALUES(8203,'arm-owner','unused','手臂项目负责人','arm@example.test','INTERNAL',NULL,'ACTIVE',0,0,'2026-01-01 00:00:00','2026-01-01 00:00:00');
            INSERT INTO project_groups(id,name,description,supplier_id,status,created_by,machine_model,robot_part_id,responsible_user_id,created_at,updated_at)
            SELECT 8204,'埃斯顿主项目','',s.id,'DRAFT',8203,'机型',rp.id,8203,'2026-01-02 03:04:05','2026-01-02 03:04:05'
            FROM robot_parts rp INNER JOIN suppliers s ON s.id=rp.supplier_id
            WHERE BINARY s.name=BINARY '埃斯顿' AND rp.part_number='C-TER151430MI';
            """, ct);
        ulong anchuan, estun;
        await using (var before = await database.Database.OpenAsync(ct))
        {
            anchuan = await before.ExecuteScalarAsync<ulong>("SELECT id FROM suppliers WHERE BINARY name=BINARY '安川'");
            estun = await before.ExecuteScalarAsync<ulong>("SELECT id FROM suppliers WHERE BINARY name=BINARY '埃斯顿'");
        }

        await migrator.MigrateAsync("20261008085919_SeedArmCatalogAndRobotTypes", ct);

        await using var conn = await database.Database.OpenAsync(ct);

        // 安川: its only part was unused, so part and supplier are gone. 埃斯顿: the used part is only
        // disabled, the unused one deleted, and the supplier stays because a project still needs it.
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM suppliers WHERE id=@Id", new { Id = anchuan }));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM suppliers WHERE id=@Id", new { Id = estun }));
        Assert.Equal(["C-TER151430MI|DISABLED"], (await conn.QueryAsync<string>(
            "SELECT CONCAT(part_number,'|',status) FROM robot_parts WHERE supplier_id=@Id", new { Id = estun })).ToArray());
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM project_groups WHERE id=8204 AND robot_part_id IS NOT NULL"));
        // Administrator data keeps its identity and status; nothing is inserted twice.
        Assert.Equal("DISABLED", await conn.ExecuteScalarAsync<string>("SELECT status FROM suppliers WHERE id=8201"));
        Assert.Equal(3, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM robot_parts WHERE supplier_id=8201"));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM suppliers WHERE BINARY name=BINARY '翼菲'"));
        Assert.Equal("DISABLED", await conn.ExecuteScalarAsync<string>("SELECT status FROM project_dictionaries WHERE id=8202"));
        Assert.Equal(5, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM project_dictionaries WHERE type='ROBOT_TYPE'"));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM suppliers WHERE BINARY name IN (BINARY '愛普生', BINARY '阿童木')"));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM robot_parts WHERE part_number IN ('C-TER20800SR','C-TLS6702S','C-TD3PM1300P5')"));
        // 6 remaining seeded suppliers + 埃斯顿 kept for its project; 24 + 16 parts + the disabled 埃斯顿 part.
        Assert.Equal(7, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM suppliers"));
        Assert.Equal(41, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM robot_parts"));
    }

    [Fact(Timeout = 120_000)]
    public async Task RobotPartCatalogUpgradePreservesLegacyProjectsAndExactSupplierIdentity()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaDatabaseScope.CreateOrSkipAsync("robot_catalog_upgrade", ct);
        await using var context = await EfTestSupport.DbContextFactory(database.Options).CreateDbContextAsync(ct);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20260923071427_RefreshTokenExpiryIndex", ct);
        await database.ExecuteAsync("""
            INSERT INTO suppliers(id,name,status,created_at,updated_at)
            VALUES(8101,'珞石','DISABLED','2026-01-01 00:00:00','2026-01-01 00:00:00'),
                  (8102,'络石','ACTIVE','2026-01-01 00:00:00','2026-01-01 00:00:00');
            INSERT INTO departments(id,name,parent_id,sort_no,status,kind,created_at,updated_at)
            VALUES(8103,'旧项目课别',NULL,0,'ACTIVE','SECTION','2026-01-01 00:00:00','2026-01-01 00:00:00');
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,department_id,status,must_change_password,failed_login_attempts,created_at,updated_at)
            VALUES(8104,'legacy-owner','unused','旧项目负责人','legacy@example.test','INTERNAL',8103,'ACTIVE',0,0,'2026-01-01 00:00:00','2026-01-01 00:00:00');
            INSERT INTO project_dictionaries(id,type,name,parent_id,sort_no,status)
            VALUES(8105,'ROBOT_VENDOR','络石',NULL,1,'ACTIVE'),
                  (8106,'ROBOT_MODEL','旧 Robot 型号原文',8105,1,'ACTIVE'),
                  (8107,'PRIORITY','旧项目优先级',NULL,1,'ACTIVE');
            INSERT INTO project_groups
              (id,name,description,supplier_id,status,created_by,machine_model,robot_vendor_id,robot_model_id,
               responsible_user_id,section_id,priority_id,expected_completion_date,created_at,updated_at)
            VALUES(8108,'旧主项目','升级保护',8102,'DRAFT',8104,'旧机型',8105,8106,8104,8103,8107,
                   '2026-12-31','2026-01-02 03:04:05','2026-01-02 03:04:05');
            INSERT INTO projects
              (id,project_group_id,name,description,supplier_id,status,created_by,machine_model,robot_vendor_id,robot_model_id,
               responsible_user_id,section_id,priority_id,expected_completion_date,created_at,updated_at)
            VALUES(8109,8108,'旧子项目','升级保护',8102,'DRAFT',8104,'旧机型',8105,8106,8104,8103,8107,
                   '2026-12-31','2026-01-02 03:04:05','2026-01-02 03:04:05');
            """, ct);

        await migrator.MigrateAsync("20260923094642_AddRobotPartCatalog", ct);
        await migrator.MigrateAsync("20260923094642_AddRobotPartCatalog", ct);

        await using var conn = await database.Database.OpenAsync(ct);
        Assert.Equal(7, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM __EFMigrationsHistory"));
        Assert.Equal(27, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM robot_parts"));
        Assert.Equal(8, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM suppliers"));
        Assert.Equal(8101UL, await conn.ExecuteScalarAsync<ulong>("SELECT id FROM suppliers WHERE BINARY name=BINARY '珞石'"));
        Assert.Equal("DISABLED", await conn.ExecuteScalarAsync<string>("SELECT status FROM suppliers WHERE id=8101"));
        Assert.Equal(8102UL, await conn.ExecuteScalarAsync<ulong>("SELECT id FROM suppliers WHERE BINARY name=BINARY '络石'"));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM robot_parts rp INNER JOIN suppliers s ON s.id=rp.supplier_id
            WHERE BINARY s.name=BINARY '络石'
            """));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM project_dictionaries WHERE type IN ('ROBOT_VENDOR','ROBOT_MODEL')"));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM project_dictionaries WHERE id=8107 AND type='PRIORITY'"));
        Assert.False(await ColumnExistsAsync(conn, "projects", "robot_vendor_id", ct));
        Assert.False(await ColumnExistsAsync(conn, "projects", "robot_model_id", ct));
        Assert.False(await ColumnExistsAsync(conn, "project_groups", "robot_vendor_id", ct));
        Assert.False(await ColumnExistsAsync(conn, "project_groups", "robot_model_id", ct));

        var group = await conn.QuerySingleAsync<LegacyProjectState>(new CommandDefinition("""
            SELECT supplier_id AS SupplierId,responsible_user_id AS ResponsibleUserId,section_id AS SectionId,
                   robot_part_id AS RobotPartId,legacy_robot_model_name AS LegacyRobotModelName,
                   expected_completion_date AS ExpectedCompletionDate,updated_at AS UpdatedAt
            FROM project_groups WHERE id=8108
            """, cancellationToken: ct));
        var project = await conn.QuerySingleAsync<LegacyProjectState>(new CommandDefinition("""
            SELECT supplier_id AS SupplierId,responsible_user_id AS ResponsibleUserId,section_id AS SectionId,
                   robot_part_id AS RobotPartId,legacy_robot_model_name AS LegacyRobotModelName,
                   expected_completion_date AS ExpectedCompletionDate,updated_at AS UpdatedAt
            FROM projects WHERE id=8109
            """, cancellationToken: ct));
        foreach (var row in new[] { group, project })
        {
            Assert.Equal(8102UL, row.SupplierId);
            Assert.Equal(8104UL, row.ResponsibleUserId);
            Assert.Equal(8103UL, row.SectionId);
            Assert.Null(row.RobotPartId);
            Assert.Equal("旧 Robot 型号原文", row.LegacyRobotModelName);
            Assert.Equal(new DateTime(2026, 12, 31), row.ExpectedCompletionDate);
            Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5), row.UpdatedAt);
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task InitializationRefusesNonemptyDatabaseWithoutChangingIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaDatabaseScope.CreateOrSkipAsync("ef_init_refuse", ct);
        await database.ExecuteAsync("CREATE TABLE sentinel(id INT NOT NULL PRIMARY KEY)", ct);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => database.InitializeWithMigrationsAsync(ct));
        await using var conn = await database.Database.OpenAsync(ct);
        Assert.True(await TableExistsAsync(conn, "sentinel", ct));
        Assert.False(await TableExistsAsync(conn, "__EFMigrationsHistory", ct));
    }

    [Fact(Timeout = 120_000)]
    public async Task ExplicitMigrationIsIdempotentForEfManagedDatabase()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaDatabaseScope.CreateOrSkipAsync("ef_migrate_repeat", ct);
        await database.InitializeWithMigrationsAsync(ct);
        await SchemaMigrations.ApplyAsync(database.Database, ct);
        await SchemaMigrations.ApplyAsync(database.Database, ct);
        await using var conn = await database.Database.OpenAsync(ct);
        Assert.Equal(ExpectedMigrations.Length,
            await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM __EFMigrationsHistory"));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM users WHERE employee_no='admin'"));
        Assert.Equal(40, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM robot_parts"));
        Assert.Equal(6, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM suppliers"));
        Assert.Equal(5, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM project_dictionaries WHERE type='ROBOT_TYPE'"));
    }

    [Fact(Timeout = 120_000)]
    public async Task MigrationRefusesEmptyOrUnmanagedNonemptyDatabase()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var empty = await SchemaDatabaseScope.CreateOrSkipAsync("ef_migrate_empty", ct))
            await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigrations.ApplyAsync(empty.Database, ct));

        await using var unmanaged = await SchemaDatabaseScope.CreateOrSkipAsync("ef_migrate_unmanaged", ct);
        await unmanaged.ExecuteAsync("CREATE TABLE sentinel(id INT NOT NULL PRIMARY KEY)", ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigrations.ApplyAsync(unmanaged.Database, ct));
        await using var conn = await unmanaged.Database.OpenAsync(ct);
        Assert.True(await TableExistsAsync(conn, "sentinel", ct));
        Assert.False(await TableExistsAsync(conn, "__EFMigrationsHistory", ct));
    }

    [Fact(Timeout = 120_000)]
    public async Task StartupRejectsMissingEmptyOrUnknownEfHistoryReadOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaDatabaseScope.CreateOrSkipAsync("ef_history_guard", ct);
        await database.InitializeWithMigrationsAsync(ct);
        await database.ExecuteAsync("DELETE FROM __EFMigrationsHistory", ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaBootstrap.ValidateAsync(database.Database, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigrations.ApplyAsync(database.Database, ct));

        await database.ExecuteAsync(
            "INSERT INTO __EFMigrationsHistory(MigrationId,ProductVersion) VALUES('99999999999999_Unknown','9.0.0')", ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaBootstrap.ValidateAsync(database.Database, ct));
        await using var conn = await database.Database.OpenAsync(ct);
        Assert.Equal("99999999999999_Unknown", await conn.ExecuteScalarAsync<string>(
            "SELECT MigrationId FROM __EFMigrationsHistory"));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM users WHERE employee_no='admin'"));
    }

    private static async Task<bool> TableExistsAsync(
        MySqlConnection connection, string table, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT 1 FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name=@table)",
            new { table }, cancellationToken: ct));

    private static async Task<bool> ColumnExistsAsync(
        MySqlConnection connection, string table, string column, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT 1 FROM information_schema.columns WHERE table_schema=DATABASE() AND table_name=@table AND column_name=@column)",
            new { table, column }, cancellationToken: ct));

    private sealed class LegacyProjectState
    {
        public ulong SupplierId { get; init; }
        public ulong ResponsibleUserId { get; init; }
        public ulong SectionId { get; init; }
        public ulong? RobotPartId { get; init; }
        public string? LegacyRobotModelName { get; init; }
        public DateTime ExpectedCompletionDate { get; init; }
        public DateTime UpdatedAt { get; init; }
    }

    internal sealed class SchemaDatabaseScope(
        MySqlConnection administration,
        string databaseName,
        AppDb database,
        AppOptions options) : IAsyncDisposable
    {
        private readonly string initialApplicationConnectionString = AppDb.BuildConnectionString(options);
        public AppOptions Options { get; } = options;
        public AppDb Database { get; } = database;

        public static async Task<SchemaDatabaseScope> CreateOrSkipAsync(
            string purpose,
            CancellationToken ct,
            string databaseCollation = "utf8mb4_unicode_ci",
            bool createDatabase = true)
        {
            var adminOptions = LocalMySqlTestServer.AdministrationOrSkip("Schema lifecycle tests");
            if (databaseCollation is not ("utf8mb4_unicode_ci" or "utf8mb4_general_ci"))
                throw new InvalidOperationException("Unsupported test database collation");
            adminOptions.AllowUserVariables = true;
            adminOptions.Pooling = false;
            var administration = new MySqlConnection(adminOptions.ConnectionString);
            await administration.OpenAsync(ct);
            // Pomelo appends its own migration-lock suffix to the schema name;
            // keep the disposable name short enough for MySQL's 64-byte lock limit.
            var databaseName = $"yf_t_{Guid.NewGuid():N}";
            try
            {
                if (createDatabase) await administration.ExecuteAsync(new CommandDefinition(
                    $"CREATE DATABASE `{databaseName}` CHARACTER SET utf8mb4 COLLATE {databaseCollation}",
                    cancellationToken: ct));
                var options = new AppOptions
                {
                    ConnectionString = new MySqlConnectionStringBuilder(adminOptions.ConnectionString)
                    {
                        Database = databaseName,
                        MaximumPoolSize = 1,
                        MinimumPoolSize = 0,
                        Pooling = true,
                    }.ConnectionString,
                    StorageRoot = Path.Combine(Path.GetTempPath(), "yf_schema_shape_storage"),
                    WorkerEnabled = false,
                };
                return new(administration, databaseName, new AppDb(options), options);
            }
            catch
            {
                try { await administration.ExecuteAsync($"DROP DATABASE IF EXISTS `{databaseName}`"); }
                finally { await administration.DisposeAsync(); }
                throw;
            }
        }

        public async Task InitializeBusinessFixtureAsync(CancellationToken ct)
        {
            await InitializeAsync(ct);
            await PrepareBusinessFixtureAsync(ct);
        }

        private async Task PrepareBusinessFixtureAsync(CancellationToken ct)
        {
            await using var db = await EfTestSupport.DbContextFactory(Options).CreateDbContextAsync(ct);
            await db.UserRoles.ExecuteDeleteAsync(ct);
            await db.Users.ExecuteDeleteAsync(ct);

            var roles = new[]
            {
                new Role { Id = 2, Name = "项目管理员", IsBuiltIn = true, Status = "ACTIVE" },
                new Role { Id = 3, Name = "内部成员", IsBuiltIn = true, Status = "ACTIVE" },
                new Role { Id = 4, Name = "供应商人员", IsBuiltIn = true, Status = "ACTIVE" },
            };
            db.Roles.AddRange(roles);
            await db.SaveChangesAsync(ct);

            var grants = new Dictionary<ulong, string[]>
            {
                [2] = ["dashboard", "project:view", "project:create", "project:update", "project:status", "project:transfer", "file:upload", "file:download", "file:preview", "message:create"],
                [3] = ["dashboard", "project:view", "file:upload", "file:download", "file:preview", "message:create"],
                [4] = ["dashboard", "project:view", "file:upload", "file:download", "file:preview", "message:create"],
            };
            var permissions = await db.Permissions.AsNoTracking().ToDictionaryAsync(item => item.Code, ct);
            db.RolePermissions.AddRange(grants.SelectMany(role => role.Value.Select(code =>
                new RolePermission { RoleId = role.Key, PermissionId = permissions[code].Id })));
            // 与部署迁移一致：能看项目列表的角色默认拿到「全部」数据范围，夹具沿用原来的“能看全部项目”前提。
            db.RoleDataScopes.AddRange(grants.Where(role => role.Value.Contains("project:view")).Select(role => new RoleDataScope
            {
                RoleId = role.Key,
                Domain = DataScopeDomains.Project,
                Scope = DataScopeValues.All,
            }));
            await db.SaveChangesAsync(ct);
        }

        public async Task InitializeAsync(CancellationToken ct)
        {
            await TestSchemaTemplate.InitializeEmptyAsync(Database, "SchemaTest#2026", ct);
        }

        /// <summary>Replays every EF migration; only for tests of initialization and migration behavior.</summary>
        public async Task InitializeWithMigrationsAsync(CancellationToken ct)
        {
            await SchemaBootstrap.InitializeEmptyAsync(Database, "SchemaTest#2026", ct);
        }

        public async Task ExecuteAsync(string sql, CancellationToken ct)
        {
            await using var conn = await Database.OpenAsync(ct);
            await conn.ExecuteAsync(new CommandDefinition(sql, cancellationToken: ct));
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                TestDatabasePoolCleanup.Clear(initialApplicationConnectionString, AppDb.BuildConnectionString(Options));
                await administration.ExecuteAsync($"DROP DATABASE IF EXISTS `{databaseName}`");
            }
            finally { await administration.DisposeAsync(); }
        }
    }
}
