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
    /// <summary>Merge marks of a row from before departments existed; department rows keep theirs per cell (<c>outsource_contact_cells</c>).</summary>
    public int MergeUp { get; set; }
    /// <summary>The department this row belongs to. Null only for a row written before the department migration finished assigning it.</summary>
    public ulong? DepartmentId { get; set; }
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
        b.Property(x => x.DepartmentId).HasColumnName("department_id");
        b.Property(x => x.Version).HasColumnName("version").HasDefaultValue(1u);
        b.Property(x => x.UpdatedBy).HasColumnName("updated_by");
        b.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("datetime(3)").HasDefaultValueSql("CURRENT_TIMESTAMP(3)");
        b.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasColumnType("datetime(3)").HasDefaultValueSql("CURRENT_TIMESTAMP(3)").ValueGeneratedOnAddOrUpdate();
        b.HasIndex(x => new { x.VendorId, x.SortNo, x.Id }).HasDatabaseName("idx_ovcr_vendor_sort");
        b.HasOne<OemCompany>().WithMany().HasForeignKey(x => x.VendorId)
            .HasConstraintName("fk_ovcr_vendor").OnDelete(DeleteBehavior.Restrict);
        b.HasOne<OutsourceContactDepartment>().WithMany().HasForeignKey(x => x.DepartmentId)
            .HasConstraintName("fk_ovcr_department").OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>One tab of a vendor's contact sheet (电控, 机构, 生产, …).</summary>
public sealed class OutsourceContactDepartment
{
    public ulong Id { get; set; }
    public ulong VendorId { get; set; }
    public string Name { get; set; } = "";
    public int SortNo { get; set; }
    public string InternalTitle { get; set; } = "";
    public string VendorTitle { get; set; } = "";
    public string HeaderNote { get; set; } = "";
    public string VendorHeaderNote { get; set; } = "";
    public uint Version { get; set; } = 1;
    /// <summary>The organisation department (<c>departments.kind = DEPARTMENT</c>) this sheet section stands for; its members maintain it. Null only for a section written before departments were tied to the organisation (administrators only).</summary>
    public ulong? OrgId { get; set; }
}

public sealed class OutsourceContactDepartmentConfig : IEntityTypeConfiguration<OutsourceContactDepartment>
{
    public void Configure(EntityTypeBuilder<OutsourceContactDepartment> b)
    {
        b.ToTable("outsource_contact_departments");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => x.Id);
        b.Property(x => x.VendorId).HasColumnName("vendor_id");
        b.Property(x => x.Name).HasColumnName("name").HasMaxLength(64).IsRequired();
        b.Property(x => x.OrgId).HasColumnName("org_id");
        b.Property(x => x.SortNo).HasColumnName("sort_no");
        b.Property(x => x.InternalTitle).HasColumnName("internal_title").HasMaxLength(64).IsRequired();
        b.Property(x => x.VendorTitle).HasColumnName("vendor_title").HasMaxLength(64).IsRequired();
        b.Property(x => x.HeaderNote).HasColumnName("header_note").HasColumnType("text").IsRequired();
        b.Property(x => x.VendorHeaderNote).HasColumnName("vendor_header_note").HasColumnType("text").IsRequired();
        b.Property(x => x.Version).HasColumnName("version").HasDefaultValue(1u);
        b.HasIndex(x => new { x.VendorId, x.Name }).IsUnique().HasDatabaseName("ux_ocd_vendor_name");
        b.HasIndex(x => new { x.VendorId, x.OrgId }).IsUnique().HasDatabaseName("ux_ocd_vendor_org");
        b.HasOne<Department>().WithMany().HasForeignKey(x => x.OrgId)
            .HasConstraintName("fk_ocd_org").OnDelete(DeleteBehavior.Restrict);
        b.HasOne<OemCompany>().WithMany().HasForeignKey(x => x.VendorId)
            .HasConstraintName("fk_ocd_vendor").OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>A column on one side of one department. <see cref="Kind"/> is project, people, text, or vendorProject.</summary>
public sealed class OutsourceContactColumn
{
    public ulong Id { get; set; }
    public ulong DepartmentId { get; set; }
    public string Side { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public int SortNo { get; set; }
}

public sealed class OutsourceContactColumnConfig : IEntityTypeConfiguration<OutsourceContactColumn>
{
    public void Configure(EntityTypeBuilder<OutsourceContactColumn> b)
    {
        b.ToTable("outsource_contact_columns");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => x.Id);
        b.Property(x => x.DepartmentId).HasColumnName("department_id");
        b.Property(x => x.Side).HasColumnName("side").HasMaxLength(16).IsRequired();
        b.Property(x => x.Name).HasColumnName("name").HasMaxLength(32).IsRequired();
        b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(16).IsRequired();
        b.Property(x => x.SortNo).HasColumnName("sort_no");
        b.HasIndex(x => new { x.DepartmentId, x.Side, x.Name }).IsUnique().HasDatabaseName("ux_occ_dept_side_name");
        b.HasOne<OutsourceContactDepartment>().WithMany().HasForeignKey(x => x.DepartmentId)
            .HasConstraintName("fk_occ_department").OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>
/// The text of one row under one column. <see cref="MergeUp"/> is 1 when the cell is merged with the cell above and
/// <see cref="MergeLeft"/> is 1 when it is merged with the cell to its left (same side); a merged rectangle has an anchor cell
/// (top-left, no mark) and every other cell marked by its position: the first column of lower rows is MergeUp only, the first row of
/// the other columns is MergeLeft only, and the interior has both.
/// </summary>
public sealed class OutsourceContactCell
{
    public ulong RowId { get; set; }
    public ulong ColumnId { get; set; }
    public string Text { get; set; } = "";
    public int MergeUp { get; set; }
    public int MergeLeft { get; set; }
}

public sealed class OutsourceContactCellConfig : IEntityTypeConfiguration<OutsourceContactCell>
{
    public void Configure(EntityTypeBuilder<OutsourceContactCell> b)
    {
        b.ToTable("outsource_contact_cells");
        b.UseCollation("utf8mb4_unicode_ci");
        b.HasKey(x => new { x.RowId, x.ColumnId });
        b.Property(x => x.RowId).HasColumnName("row_id");
        b.Property(x => x.ColumnId).HasColumnName("column_id");
        b.Property(x => x.Text).HasColumnName("text").HasColumnType("text").IsRequired();
        b.Property(x => x.MergeUp).HasColumnName("merge_up").HasDefaultValue(0);
        b.Property(x => x.MergeLeft).HasColumnName("merge_left").HasDefaultValue(0);
        b.HasOne<OutsourceVendorContactRow>().WithMany().HasForeignKey(x => x.RowId)
            .HasConstraintName("fk_ocell_row").OnDelete(DeleteBehavior.Restrict);
        b.HasOne<OutsourceContactColumn>().WithMany().HasForeignKey(x => x.ColumnId)
            .HasConstraintName("fk_ocell_column").OnDelete(DeleteBehavior.Restrict);
    }
}
