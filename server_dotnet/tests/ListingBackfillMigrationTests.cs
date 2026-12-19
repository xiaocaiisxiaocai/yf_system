using Dapper;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Yf.Api.Tests;

/// <summary>
/// AddRequirementStartAndTransferListing stores values the lists used to recompute on every read; the upgrade must
/// fill them for existing data with exactly the rules those reads applied.
/// </summary>
[Collection(ConnectionLifecycleCollectionDefinition.Name)]
public sealed class ListingBackfillMigrationTests
{
    private const string Before = "20261218120000_AddOutsourceRevertToSent";

    [Fact(Timeout = 180_000)]
    public async Task UpgradeBackfillsRequirementStartsAndPurgedTransfersWithTheFormerReadRules()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("listing_backfill", ct);
        await database.InitializeAsync(ct);
        await using var context = await EfTestSupport.DbContextFactory(database.Options).CreateDbContextAsync(ct);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync(Before, ct);
        // Only the rows the backfill reads matter; their parents are irrelevant to it.
        await database.ExecuteAsync("""
            SET FOREIGN_KEY_CHECKS=0;
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,status,must_change_password)
            VALUES(71001,'bf-internal','x','内部','','INTERNAL',NULL,'ACTIVE',0),
                  (71002,'bf-supplier','x','厂商','','SUPPLIER',71000,'ACTIVE',0);
            INSERT INTO projects(id,name,supplier_id,status,created_by,responsible_user_id,updated_at)
            VALUES(72001,'混合',71000,'IN_PROGRESS',71001,71001,'2026-10-01 00:00:00.000'),
                  (72002,'只有厂商',71000,'IN_PROGRESS',71001,71001,'2026-10-01 00:00:00.000'),
                  (72003,'只有留言',71000,'IN_PROGRESS',71001,71001,'2026-10-01 00:00:00.000'),
                  (72004,'留言更早',71000,'IN_PROGRESS',71001,71001,'2026-10-01 00:00:00.000');
            INSERT INTO messages(id,project_id,sender_id,content,status,created_at)
            VALUES(73001,72001,71002,'厂商先留言','NORMAL','2026-11-01 08:00:00.000'),
                  (73002,72001,71001,'内部留言','DELETED','2026-11-02 09:00:00.000'),
                  (73003,72002,71002,'厂商留言','NORMAL','2026-11-01 08:00:00.000'),
                  (73004,72003,71001,'内部留言','NORMAL','2026-11-05 10:00:00.000'),
                  (73005,72004,71001,'内部留言','NORMAL','2026-11-04 10:00:00.000');
            INSERT INTO files(id,project_id,uploader_id,direction,original_name,stored_name,ext,size_bytes,sha256,storage_path,status,created_at)
            VALUES(74001,72001,71001,'C2S','复制来.txt','copied.txt','txt',1,REPEAT('a',64),'files/copied.txt','AVAILABLE','2026-11-01 08:30:00.000'),
                  (74002,72001,71002,'S2C','厂商文件.txt','supplier.txt','txt',1,REPEAT('b',64),'files/supplier.txt','AVAILABLE','2026-11-01 08:40:00.000'),
                  (74003,72001,71001,'C2S','内部文件.txt','own.txt','txt',1,REPEAT('c',64),'files/own.txt','AVAILABLE','2026-11-03 10:00:00.000'),
                  (74004,72001,71001,'C2S','更早.txt','early.txt','txt',1,REPEAT('d',64),'files/early.txt','WITHDRAWN','2026-11-01 12:00:00.000'),
                  (74005,72002,71002,'S2C','厂商文件.txt','s2.txt','txt',1,REPEAT('e',64),'files/s2.txt','AVAILABLE','2026-11-01 09:00:00.000'),
                  (74006,72004,71001,'C2S','内部文件.txt','own4.txt','txt',1,REPEAT('f',64),'files/own4.txt','AVAILABLE','2026-11-06 10:00:00.000');
            INSERT INTO file_copy_refs(copy_id,source_file_id,target_file_id,source_file_name,target_file_name,created_at)
            VALUES(75001,74900,74001,'复制来.txt','复制来.txt','2026-11-01 08:30:00.000');

            INSERT INTO oem_transfers(id,direction,oem_company_id,title,lifecycle_status,retention_template_id,sent_at,created_at,updated_at,concurrency_version)
            VALUES(81001,'INTERNAL_TO_OEM',1,'全部清除','RELEASED',1,'2026-11-10 08:00:00.000','2026-11-09 08:00:00.000','2026-11-20 08:00:00.000',3),
                  (81002,'INTERNAL_TO_OEM',1,'部分清除','RELEASED',1,'2026-11-10 09:00:00.000','2026-11-09 09:00:00.000','2026-11-20 08:00:00.000',3),
                  (81003,'OEM_TO_INTERNAL',1,'移除的不算','RELEASED',1,'2026-11-10 10:00:00.000','2026-11-09 10:00:00.000','2026-11-20 08:00:00.000',3),
                  (81004,'OEM_TO_INTERNAL',1,'只有移除的','RELEASED',1,'2026-11-10 11:00:00.000','2026-11-09 11:00:00.000','2026-11-20 08:00:00.000',3),
                  (81005,'INTERNAL_TO_OEM',1,'没有文件','ABANDONED',1,NULL,'2026-11-12 08:00:00.000','2026-11-20 08:00:00.000',3);
            INSERT INTO oem_transfer_files(id,transfer_id,original_name,stored_name,ext,size_bytes,sha256,storage_path,
                payload_status,scan_status,purge_reason,purge_attempt_count,concurrency_version,created_at,updated_at)
            VALUES(82001,81001,'a.pdf','s82001','pdf',1,REPEAT('a',64),'p/82001','PURGED','VALID','RETENTION',0,0,'2026-11-09 08:00:00.000','2026-11-20 08:00:00.000'),
                  (82002,81001,'b.pdf','s82002','pdf',1,REPEAT('a',64),'p/82002','PURGED','INVALID','BLOCKED',0,0,'2026-11-09 08:00:00.000','2026-11-20 08:00:00.000'),
                  (82003,81002,'c.pdf','s82003','pdf',1,REPEAT('a',64),'p/82003','PURGED','VALID','RETENTION',0,0,'2026-11-09 08:00:00.000','2026-11-20 08:00:00.000'),
                  (82004,81002,'d.pdf','s82004','pdf',1,REPEAT('a',64),'p/82004','AVAILABLE','VALID',NULL,0,0,'2026-11-09 08:00:00.000','2026-11-20 08:00:00.000'),
                  (82005,81003,'e.pdf','s82005','pdf',1,REPEAT('a',64),'p/82005','PURGED','VALID','RETENTION',0,0,'2026-11-09 08:00:00.000','2026-11-20 08:00:00.000'),
                  (82006,81003,'f.pdf','s82006','pdf',1,REPEAT('a',64),'p/82006','AVAILABLE','VALID','FILE_REMOVED',0,0,'2026-11-09 08:00:00.000','2026-11-20 08:00:00.000'),
                  (82007,81004,'g.pdf','s82007','pdf',1,REPEAT('a',64),'p/82007','PURGED','VALID','FILE_REMOVED',0,0,'2026-11-09 08:00:00.000','2026-11-20 08:00:00.000');
            SET FOREIGN_KEY_CHECKS=1;
            """, ct);

        await migrator.MigrateAsync(cancellationToken: ct);

        await using var connection = await database.Database.OpenAsync(ct);
        var projects = (await connection.QueryAsync<(ulong Id, DateTime? Started, DateTime Updated)>(new CommandDefinition(
                "SELECT id, requirement_started_at, updated_at FROM projects WHERE id BETWEEN 72001 AND 72004", cancellationToken: ct)))
            .ToDictionary(row => row.Id);
        // Copied and supplier files and supplier messages never count; withdrawn or deleted internal content does.
        Assert.Equal(new DateTime(2026, 11, 1, 12, 0, 0), projects[72001].Started);
        Assert.Null(projects[72002].Started);
        Assert.Equal(new DateTime(2026, 11, 5, 10, 0, 0), projects[72003].Started);
        Assert.Equal(new DateTime(2026, 11, 4, 10, 0, 0), projects[72004].Started);
        Assert.All(projects.Values, row => Assert.Equal(new DateTime(2026, 10, 1), row.Updated));

        var transfers = (await connection.QueryAsync<(ulong Id, bool Purged, DateTime Listed, DateTime Updated, ulong Version)>(new CommandDefinition(
                "SELECT id, files_purged, listed_at, updated_at, concurrency_version FROM oem_transfers WHERE id BETWEEN 81001 AND 81005",
                cancellationToken: ct)))
            .ToDictionary(row => row.Id);
        // History needs at least one counted file and every counted one PURGED; files removed from a draft never count.
        Assert.True(transfers[81001].Purged);
        Assert.False(transfers[81002].Purged);
        Assert.True(transfers[81003].Purged);
        Assert.False(transfers[81004].Purged);
        Assert.False(transfers[81005].Purged);
        Assert.Equal(new DateTime(2026, 11, 10, 8, 0, 0), transfers[81001].Listed);
        Assert.Equal(new DateTime(2026, 11, 12, 8, 0, 0), transfers[81005].Listed);
        Assert.All(transfers.Values, row => Assert.Equal((new DateTime(2026, 11, 20, 8, 0, 0), 3UL), (row.Updated, row.Version)));

        // listed_at follows the submit time when a draft is sent later.
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE oem_transfers SET sent_at='2026-11-13 08:00:00.000' WHERE id=81005", cancellationToken: ct));
        Assert.Equal(new DateTime(2026, 11, 13, 8, 0, 0), await connection.ExecuteScalarAsync<DateTime>(new CommandDefinition(
            "SELECT listed_at FROM oem_transfers WHERE id=81005", cancellationToken: ct)));
    }
}
