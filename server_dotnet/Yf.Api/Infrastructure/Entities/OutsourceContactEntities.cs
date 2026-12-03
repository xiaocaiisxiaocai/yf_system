using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Yf.Api.Modules.Oem.Data;

namespace Yf.Api.Infrastructure.Entities;

/// <summary>One contact sheet per vendor (外协管理设定 → 厂商与账号): the shared 串接工作 text lives here.</summary>
public sealed class OutsourceVendorContactSheet
{
    public ulong VendorId { get; set; }
    /// <summary>Free text shown as one merged line above the rows (e.g. the vendor's web address and department managers).</summary>
    public string HeaderNote { get; set; } = "";
    /// <summary>The vendor's own header note (URL, its managers…); <see cref="HeaderNote"/> is the company's.</summary>
    public string VendorHeaderNote { get; set; } = "";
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
        b.Property(x => x.HeaderNote).HasColumnName("header_note").HasColumnType("text").IsRequired();
        b.Property(x => x.VendorHeaderNote).HasColumnName("vendor_header_note").HasColumnType("text").IsRequired();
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
    /// <summary>The four people cells are free text: one block per person (name, 电话：, 邮箱：, 微信：), blocks separated by a blank line.</summary>
    public string InternalWindow { get; set; } = "";
    public string InternalManager { get; set; } = "";
    public string VendorWindow { get; set; } = "";
    public string VendorManager { get; set; } = "";
    /// <summary>The project name as the vendor calls it (may differ from <see cref="Project"/>); empty = same as the internal name.</summary>
    public string VendorProject { get; set; } = "";
    /// <summary>串接工作 of this project (free text, merge-able with the row above like the other text columns).</summary>
    public string Handoff { get; set; } = "";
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
        b.Property(x => x.InternalWindow).HasColumnName("internal_window").HasColumnType("text").IsRequired();
        b.Property(x => x.InternalManager).HasColumnName("internal_manager").HasColumnType("text").IsRequired();
        b.Property(x => x.VendorWindow).HasColumnName("vendor_window").HasColumnType("text").IsRequired();
        b.Property(x => x.VendorManager).HasColumnName("vendor_manager").HasColumnType("text").IsRequired();
        b.Property(x => x.VendorProject).HasColumnName("vendor_project").HasMaxLength(64).IsRequired();
        b.Property(x => x.Handoff).HasColumnName("handoff").HasColumnType("text").IsRequired();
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
