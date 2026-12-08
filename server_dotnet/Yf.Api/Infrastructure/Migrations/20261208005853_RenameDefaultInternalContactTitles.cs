using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RenameDefaultInternalContactTitles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The 迅得 side title used to default to a fixed 「迅得研发窗口」 whatever the department was called. Titles that still
            // carry that default now follow the department (「迅得电控研发窗口」); titles someone typed themselves are untouched.
            migrationBuilder.Sql("""
                UPDATE outsource_contact_departments
                SET internal_title = LEFT(CONCAT('迅得', name, '窗口'), 64)
                WHERE internal_title = '迅得研发窗口' AND name <> '研发';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The renamed titles are ordinary editable text and cannot be told apart from ones typed later; keeping them is harmless.
        }
    }
}
