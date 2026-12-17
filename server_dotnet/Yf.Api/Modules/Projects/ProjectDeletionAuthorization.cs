using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.Projects;

/// <summary>
/// Section supervision qualifies an actor to transfer with project:transfer. It never grants project:delete.
/// </summary>
internal sealed record ProjectDeletionScope(
    bool CanDelete, IReadOnlySet<ulong> SupervisedSectionIds, bool IsAdministrator = false)
{
    internal bool CanSupervise(ulong? sectionId) =>
        IsAdministrator || sectionId is ulong id && SupervisedSectionIds.Contains(id);
}

/// <summary>
/// Visibility is checked separately. All internal users need the effective deletion permission.
/// </summary>
internal static class ProjectDeletionAuthorization
{
    /// <summary>
    /// Sections whose own leader, or whose parent department's or division's leader, is <paramref name="userId"/>.
    /// A disabled organization grants no authority: every level from the section up to the leader's must be active.
    /// </summary>
    internal static IQueryable<ulong> SectionsLedBy(YfDbContext db, ulong userId)
    {
        var departments = db.Departments;
        return departments.Where(section => section.Kind == "SECTION" && section.Status == AccountStatuses.Active
                && (section.LeaderAccountId == userId
                    || departments.Any(department => department.Id == section.ParentId
                        && department.Kind == "DEPARTMENT" && department.Status == AccountStatuses.Active
                        && (department.LeaderAccountId == userId
                            || departments.Any(division => division.Id == department.ParentId
                                && division.Kind == "DIVISION" && division.Status == AccountStatuses.Active
                                && division.LeaderAccountId == userId)))))
            .Select(section => section.Id);
    }

    internal static async Task<ProjectDeletionScope> LoadScopeAsync(
        MySqlConnection conn, MySqlTransaction? tx, CurrentUser current, CancellationToken ct)
    {
        if (!current.IsInternal) return new(false, new HashSet<ulong>());
        var explicitPermission = await AccessService.HasPermissionAsync(conn, tx, current.Id, "project:delete", ct);
        // Holding every permission is not the same as being the administrator: only the built-in role may transfer on that basis.
        if (await AccessService.IsSystemAdminAsync(conn, tx, current.Id, ct))
            return new(explicitPermission, new HashSet<ulong>(), true);
        await using var db = EfDb.Use(conn, tx);
        var sections = await SectionsLedBy(db, current.Id).ToHashSetAsync(ct);
        return new(explicitPermission, sections);
    }
}
