using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.Projects;

/// <summary>
/// Keeps <c>projects.requirement_started_at</c>: when an internal account first put a file or message on the project.
/// Withdrawn, deleted or later purged content keeps it, and files carried over by a project copy never set it (they are
/// inserted by <c>ProjectCopyService</c>, which does not call this). Stored once instead of being recomputed on every
/// list read, which used to scan each listed project's files and messages.
/// </summary>
internal static class ProjectRequirementStart
{
    /// <summary>
    /// Call inside the transaction that inserts the content, after the project row lock. Leaves <c>updated_at</c>
    /// alone: it is the project edit form's concurrency baseline, and posting content is not an edit.
    /// </summary>
    internal static Task RecordAsync(YfDbContext db, ulong projectId, DateTime at, CancellationToken ct) =>
        db.Projects.Where(project => project.Id == projectId
                && (project.RequirementStartedAt == null || project.RequirementStartedAt > at))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(project => project.RequirementStartedAt, (DateTime?)at)
                .SetProperty(project => project.UpdatedAt, project => project.UpdatedAt), ct);
}
