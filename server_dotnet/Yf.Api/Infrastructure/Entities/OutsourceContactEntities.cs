using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Yf.Api.Modules.Oem.Data;

namespace Yf.Api.Infrastructure.Entities;

public sealed class OutsourceContactPerson
{
    public ulong Id { get; set; }
    public string ScopeType { get; set; } = null!;
    public ulong? VendorId { get; set; }
    public ulong? UserId { get; set; }
    public string Name { get; set; } = null!;
    public string Phone { get; set; } = null!;
    public string? Email { get; set; }
    public string? Wechat { get; set; }
    /// <summary>PERSON, or DEPARTMENT for a role/department without a fixed contact (phone optional).</summary>
    public string Kind { get; set; } = "PERSON";
    public string? TitleHint { get; set; }
    public string Status { get; set; } = AccountStatuses.Active;
    public ulong? UpdatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class OutsourceContactPersonConfig : IEntityTypeConfiguration<OutsourceContactPerson>
{
    public void Configure(EntityTypeBuilder<OutsourceContactPerson> b)
    {
        b.ToTable("outsource_contact_people");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => x.Id);
        b.Property(x => x.ScopeType).HasColumnName("scope_type").HasMaxLength(16).IsRequired();
        b.Property(x => x.VendorId).HasColumnName("vendor_id");
        b.Property(x => x.UserId).HasColumnName("user_id");
        b.Property(x => x.Name).HasColumnName("name").HasMaxLength(64).IsRequired();
        b.Property(x => x.Phone).HasColumnName("phone").HasMaxLength(32).IsRequired();
        b.Property(x => x.Email).HasColumnName("email").HasMaxLength(128);
        b.Property(x => x.Wechat).HasColumnName("wechat").HasMaxLength(64);
        b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(16).IsRequired().HasDefaultValue("PERSON");
        b.Property(x => x.TitleHint).HasColumnName("title_hint").HasMaxLength(128);
        b.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).IsRequired().HasDefaultValue(AccountStatuses.Active);
        b.Property(x => x.UpdatedBy).HasColumnName("updated_by");
        b.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("datetime(3)").HasDefaultValueSql("CURRENT_TIMESTAMP(3)");
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasColumnType("datetime(3)").HasDefaultValueSql("CURRENT_TIMESTAMP(3)").ValueGeneratedOnAddOrUpdate();
        b.HasIndex(x => x.UserId).IsUnique().HasDatabaseName("uk_ocp_user_id");
        b.HasIndex(x => new { x.ScopeType, x.VendorId, x.Status }).HasDatabaseName("idx_ocp_scope_vendor_status");
        b.HasIndex(x => x.Phone).HasDatabaseName("idx_ocp_phone");
        b.HasOne<OemCompany>().WithMany().HasForeignKey(x => x.VendorId)
            .HasConstraintName("fk_ocp_vendor").OnDelete(DeleteBehavior.Restrict);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId)
            .HasConstraintName("fk_ocp_user").OnDelete(DeleteBehavior.SetNull);
    }
}

/// <summary>One contact sheet per vendor (外协管理设定 → 厂商与账号): the shared 串接工作 text lives here.</summary>
public sealed class OutsourceVendorContactSheet
{
    public ulong VendorId { get; set; }
    public string HandoffText { get; set; } = "";
    /// <summary>Free text shown as one merged line above the rows (e.g. the vendor's web address and department managers).</summary>
    public string HeaderNote { get; set; } = "";
    public uint Version { get; set; } = 1;
    public ulong? UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class OutsourceVendorContactSheetConfig : IEntityTypeConfiguration<OutsourceVendorContactSheet>
{
    public void Configure(EntityTypeBuilder<OutsourceVendorContactSheet> b)
    {
        b.ToTable("outsource_vendor_contact_sheets");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => x.VendorId);
        b.Property(x => x.VendorId).HasColumnName("vendor_id").ValueGeneratedNever();
        b.Property(x => x.HandoffText).HasColumnName("handoff_text").HasColumnType("text").IsRequired();
        b.Property(x => x.HeaderNote).HasColumnName("header_note").HasColumnType("text").IsRequired();
        b.Property(x => x.Version).HasColumnName("version").HasDefaultValue(1u);
        b.Property(x => x.UpdatedBy).HasColumnName("updated_by");
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasColumnType("datetime(3)").HasDefaultValueSql("CURRENT_TIMESTAMP(3)").ValueGeneratedOnAddOrUpdate();
        b.HasOne<OemCompany>().WithMany().HasForeignKey(x => x.VendorId)
            .HasConstraintName("fk_ovcs_vendor").OnDelete(DeleteBehavior.Restrict);
    }
}

public sealed class OutsourceVendorContactRow
{
    public ulong Id { get; set; }
    public ulong VendorId { get; set; }
    public int SortNo { get; set; }
    public string Project { get; set; } = null!;
    public string InternalNote { get; set; } = "";
    public string GroupChat { get; set; } = "";
    public string Remark { get; set; } = "";
    /// <summary>Bit per column (<see cref="Yf.Api.Modules.Outsource.ContactCells.Bit"/>): the cell is merged with the cell above it.</summary>
    public int MergeUp { get; set; }
    public uint Version { get; set; } = 1;
    public ulong? UpdatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class OutsourceVendorContactRowConfig : IEntityTypeConfiguration<OutsourceVendorContactRow>
{
    public void Configure(EntityTypeBuilder<OutsourceVendorContactRow> b)
    {
        b.ToTable("outsource_vendor_contact_rows");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => x.Id);
        b.Property(x => x.VendorId).HasColumnName("vendor_id");
        b.Property(x => x.SortNo).HasColumnName("sort_no").HasDefaultValue(0);
        b.Property(x => x.Project).HasColumnName("project").HasMaxLength(64).IsRequired();
        b.Property(x => x.InternalNote).HasColumnName("internal_note").HasMaxLength(1000).IsRequired();
        b.Property(x => x.GroupChat).HasColumnName("group_chat").HasMaxLength(200).IsRequired();
        b.Property(x => x.Remark).HasColumnName("remark").HasMaxLength(1000).IsRequired();
        b.Property(x => x.MergeUp).HasColumnName("merge_up").HasDefaultValue(0);
        b.Property(x => x.Version).HasColumnName("version").HasDefaultValue(1u);
        b.Property(x => x.UpdatedBy).HasColumnName("updated_by");
        b.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("datetime(3)").HasDefaultValueSql("CURRENT_TIMESTAMP(3)");
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasColumnType("datetime(3)").HasDefaultValueSql("CURRENT_TIMESTAMP(3)").ValueGeneratedOnAddOrUpdate();
        b.HasIndex(x => new { x.VendorId, x.SortNo, x.Id }).HasDatabaseName("idx_ovcr_vendor_sort");
        b.HasOne<OemCompany>().WithMany().HasForeignKey(x => x.VendorId)
            .HasConstraintName("fk_ovcr_vendor").OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>Which people a row shows in each of its four people slots; people are shared master records (referenced, not copied).</summary>
public sealed class OutsourceVendorContactRowPerson
{
    public ulong RowId { get; set; }
    public string Slot { get; set; } = null!;
    public ulong PersonId { get; set; }
    public int SortNo { get; set; }
}

public sealed class OutsourceVendorContactRowPersonConfig : IEntityTypeConfiguration<OutsourceVendorContactRowPerson>
{
    public void Configure(EntityTypeBuilder<OutsourceVendorContactRowPerson> b)
    {
        b.ToTable("outsource_vendor_contact_row_people");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => new { x.RowId, x.Slot, x.PersonId });
        b.Property(x => x.RowId).HasColumnName("row_id");
        b.Property(x => x.Slot).HasColumnName("slot").HasMaxLength(24).IsRequired();
        b.Property(x => x.PersonId).HasColumnName("person_id");
        b.Property(x => x.SortNo).HasColumnName("sort_no").HasDefaultValue(0);
        b.HasIndex(x => x.PersonId).HasDatabaseName("idx_ovcrp_person");
        b.HasOne<OutsourceVendorContactRow>().WithMany().HasForeignKey(x => x.RowId)
            .HasConstraintName("fk_ovcrp_row").OnDelete(DeleteBehavior.Cascade);
        b.HasOne<OutsourceContactPerson>().WithMany().HasForeignKey(x => x.PersonId)
            .HasConstraintName("fk_ovcrp_person").OnDelete(DeleteBehavior.Restrict);
    }
}
