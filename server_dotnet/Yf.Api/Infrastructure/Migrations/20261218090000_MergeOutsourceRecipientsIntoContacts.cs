using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Yf.Api.Infrastructure.Migrations;

[DbContext(typeof(YfDbContext))]
[Migration("20261218090000_MergeOutsourceRecipientsIntoContacts")]
public sealed class MergeOutsourceRecipientsIntoContacts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>("email", "oem_company_contacts",
            type: "varchar(254)", maxLength: 254, nullable: true,
            oldClrType: typeof(string), oldType: "varchar(128)", oldMaxLength: 128, oldNullable: true);
        migrationBuilder.AddColumn<bool>("outsource_recipient", "oem_company_contacts",
            type: "tinyint(1)", nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<bool>("transfer_recipient", "oem_company_contacts",
            type: "tinyint(1)", nullable: false, defaultValue: true);

        migrationBuilder.Sql("""
            DROP TEMPORARY TABLE IF EXISTS yf_email_matches, yf_missing_contacts, yf_contact_digits,
                yf_contact_name_slots, yf_contact_name_slot_copy, yf_missing_contact_order;
            CREATE TEMPORARY TABLE yf_email_matches (
                email_id bigint unsigned PRIMARY KEY,
                contact_id bigint unsigned NULL
            );
            INSERT INTO yf_email_matches
            SELECT e.id, (
                SELECT c.id FROM oem_company_contacts c
                WHERE c.oem_company_id=e.vendor_id
                AND LOWER(TRIM(c.email)) COLLATE utf8mb4_bin = LOWER(TRIM(e.email)) COLLATE utf8mb4_bin
                ORDER BY (c.status='ACTIVE') DESC, c.sort_no, c.id LIMIT 1
            ) FROM outsource_vendor_emails e;

            UPDATE oem_company_contacts c
            JOIN yf_email_matches m ON m.contact_id=c.id
            SET c.outsource_recipient=1;

            CREATE TEMPORARY TABLE yf_missing_contacts AS
            SELECT e.id, e.vendor_id, e.email, e.created_at, e.updated_at, e.created_by
            FROM outsource_vendor_emails e JOIN yf_email_matches m ON m.email_id=e.id
            WHERE m.contact_id IS NULL;

            -- Reserve unique names against all existing names, including disabled contacts. Cap
            -- the generated candidates well above the directory and legacy mailbox limits.
            CREATE TEMPORARY TABLE yf_contact_digits AS
            SELECT 0 d UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4
            UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9;
            CREATE TEMPORARY TABLE yf_contact_name_slots AS
            SELECT candidates.vendor_id, candidates.n, candidates.name
            FROM (
                SELECT v.id vendor_id, slots.n,
                    CONCAT(LEFT(v.name, 64-CHAR_LENGTH(slots.suffix)), slots.suffix) COLLATE utf8mb4_unicode_ci name
                FROM (
                    SELECT vendor_id, COUNT(*) missing FROM yf_missing_contacts GROUP BY vendor_id
                ) missing
                JOIN oem_companies v ON v.id=missing.vendor_id
                LEFT JOIN (
                    SELECT oem_company_id, COUNT(*) occupied FROM oem_company_contacts GROUP BY oem_company_id
                ) contacts ON contacts.oem_company_id=v.id
                JOIN (
                    SELECT n, IF(n=1,'负责人',CONCAT('负责人 ',n)) suffix
                    FROM (
                        SELECT a.d+10*b.d+100*c.d+1 n FROM yf_contact_digits a
                        CROSS JOIN (SELECT 0 d UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4
                            UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9) b
                        CROSS JOIN (SELECT 0 d UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4
                            UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9) c
                    ) numbers
                ) slots ON slots.n <= missing.missing + IFNULL(contacts.occupied,0)
            ) candidates
            LEFT JOIN oem_company_contacts existing ON existing.oem_company_id=candidates.vendor_id AND existing.name=candidates.name
            WHERE existing.id IS NULL;

            -- Separate copies avoid MySQL's restriction on referencing one temporary table twice.
            CREATE TEMPORARY TABLE yf_contact_name_slot_copy AS SELECT * FROM yf_contact_name_slots;
            CREATE TEMPORARY TABLE yf_missing_contact_order AS SELECT id, vendor_id FROM yf_missing_contacts;
            INSERT INTO oem_company_contacts
                (oem_company_id,name,email,sort_no,status,created_by,created_at,updated_at,outsource_recipient,transfer_recipient)
            SELECT m.vendor_id,s.name,TRIM(m.email),9999,'ACTIVE',m.created_by,m.created_at,m.updated_at,1,0
            FROM yf_missing_contacts m
            LEFT JOIN (
                SELECT a.vendor_id,a.n,a.name,COUNT(*) position_no FROM yf_contact_name_slots a
                JOIN yf_contact_name_slot_copy b ON b.vendor_id=a.vendor_id AND b.n<=a.n
                GROUP BY a.vendor_id,a.n,a.name
            ) s ON s.vendor_id=m.vendor_id
            AND s.position_no=(SELECT COUNT(*) FROM yf_missing_contact_order r WHERE r.vendor_id=m.vendor_id AND r.id<=m.id);
            DROP TEMPORARY TABLE yf_email_matches, yf_missing_contacts, yf_contact_digits,
                yf_contact_name_slots, yf_contact_name_slot_copy, yf_missing_contact_order;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // MySQL 5.7 has no IF/SIGNAL block outside a routine. A named duplicate key
        // stops the downgrade before any persistent DDL if old code would change routing.
        migrationBuilder.Sql("""
            DROP TEMPORARY TABLE IF EXISTS yf_recipient_rollback_guard;
            CREATE TEMPORARY TABLE yf_recipient_rollback_guard (
                id int NOT NULL,
                UNIQUE KEY restore_pre_upgrade_backup_for_recipient_rollback (id)
            );
            INSERT INTO yf_recipient_rollback_guard VALUES(1);
            INSERT INTO yf_recipient_rollback_guard SELECT 1 FROM DUAL WHERE
                EXISTS(SELECT 1 FROM oem_company_contacts WHERE transfer_recipient=0 OR CHAR_LENGTH(email)>128)
                OR EXISTS(
                    SELECT 1 FROM oem_company_contacts c WHERE c.outsource_recipient=1
                    AND NOT EXISTS(SELECT 1 FROM outsource_vendor_emails e WHERE e.vendor_id=c.oem_company_id
                        AND LOWER(TRIM(c.email)) COLLATE utf8mb4_bin=LOWER(TRIM(e.email)) COLLATE utf8mb4_bin)
                )
                OR EXISTS(
                    SELECT 1 FROM outsource_vendor_emails e WHERE NOT EXISTS(
                        SELECT 1 FROM oem_company_contacts c WHERE c.oem_company_id=e.vendor_id AND c.outsource_recipient=1
                        AND LOWER(TRIM(c.email)) COLLATE utf8mb4_bin=LOWER(TRIM(e.email)) COLLATE utf8mb4_bin)
                );
            DROP TEMPORARY TABLE yf_recipient_rollback_guard;
            """);
        migrationBuilder.DropColumn("outsource_recipient", "oem_company_contacts");
        migrationBuilder.DropColumn("transfer_recipient", "oem_company_contacts");
        migrationBuilder.AlterColumn<string>("email", "oem_company_contacts",
            type: "varchar(128)", maxLength: 128, nullable: true,
            oldClrType: typeof(string), oldType: "varchar(254)", oldMaxLength: 254, oldNullable: true);
    }
}
