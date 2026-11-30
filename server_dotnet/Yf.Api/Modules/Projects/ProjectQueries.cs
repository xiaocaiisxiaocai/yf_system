using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.Projects;

/// <summary>
/// Common project read model. Callers must apply their authorized scope before
/// materialization; per-user receipts and permission-filtered lineage are not
/// part of this projection.
/// </summary>
internal static class ProjectQueries
{
    internal static IQueryable<ProjectRow> Rows(YfDbContext db) =>
        from project in db.Projects.AsNoTracking()
        join supplier in db.Suppliers on project.SupplierId equals supplier.Id into suppliers
        from supplier in suppliers.DefaultIfEmpty()
        join creator in db.Users on project.CreatedBy equals creator.Id into creators
        from creator in creators.DefaultIfEmpty()
        join robotPart in db.RobotParts on project.RobotPartId equals (ulong?)robotPart.Id into robotParts
        from robotPart in robotParts.DefaultIfEmpty()
        join responsibleUser in db.Users on project.ResponsibleUserId equals (ulong?)responsibleUser.Id into responsibleUsers
        from responsibleUser in responsibleUsers.DefaultIfEmpty()
        join section in db.Departments.Where(department => department.Kind == "SECTION")
            on project.SectionId equals (ulong?)section.Id into sections
        from section in sections.DefaultIfEmpty()
        join priority in db.ProjectDictionaries on project.PriorityId equals (ulong?)priority.Id into priorities
        from priority in priorities.DefaultIfEmpty()
        join robotType in db.ProjectDictionaries on project.RobotTypeId equals (ulong?)robotType.Id into robotTypes
        from robotType in robotTypes.DefaultIfEmpty()
        select new ProjectRow
        {
            Id = project.Id,
            Name = project.Name,
            Description = project.Description,
            SupplierId = project.SupplierId,
            SupplierName = supplier.Name,
            Status = project.Status,
            CreatedBy = project.CreatedBy,
            CreatedByName = creator.RealName,
            CreatedAt = project.CreatedAt,
            UpdatedAt = project.UpdatedAt,
            MachineModel = project.MachineModel,
            RobotPartId = project.RobotPartId,
            RobotPartNumber = robotPart.PartNumber,
            RobotModelName = robotPart.Model ?? project.LegacyRobotModelName,
            LegacyRobotModelName = project.LegacyRobotModelName,
            ResponsibleUserId = project.ResponsibleUserId,
            ResponsibleUserEmployeeNo = responsibleUser.EmployeeNo,
            ResponsibleUserName = responsibleUser.RealName,
            RobotOwnerName = project.RobotOwnerName,
            SectionId = project.SectionId,
            SectionName = section.Name,
            PriorityId = project.PriorityId,
            PriorityName = priority.Name,
            RobotTypeId = project.RobotTypeId,
            RobotTypeName = robotType.Name,
            ExpectedCompletionDate = project.ExpectedCompletionDate.HasValue
                ? project.ExpectedCompletionDate.GetValueOrDefault().ToDateTime(TimeOnly.MinValue) : null,
            CompletedAt = project.CompletedAt,
            MaterialReviewStatus = project.MaterialReviewStatus,
            MaterialReviewFileId = project.MaterialReviewFileId,
            MaterialReviewReason = project.MaterialReviewReason,
            LatestSupplierFileId = project.Status == ProjectStatuses.InProgress
                ? db.Files.Where(file => file.ProjectId == project.Id && file.Status == FileStatuses.Available
                        && file.Direction == "S2C"
                        && (project.MaterialFileFloor == null || file.Id > project.MaterialFileFloor))
                    .Select(file => (ulong?)file.Id).Max()
                : null,
            // Requirement start: the first file or message an internal account put on the project, withdrawn or
            // deleted ones included. Files carried over by a project copy are not the copier's own content.
            FirstInternalFileAt = db.Files
                .Where(file => file.ProjectId == project.Id && file.Direction == "C2S"
                    && !db.FileCopyRefs.Any(reference => reference.TargetFileId == file.Id))
                .Select(file => (DateTime?)file.CreatedAt).Min(),
            FirstInternalMessageAt = (from message in db.Messages
                    join sender in db.Users on message.SenderId equals sender.Id
                    where message.ProjectId == project.Id && sender.SupplierId == null
                    select (DateTime?)message.CreatedAt).Min(),
            HasCopyHistory = db.ProjectCopies.Any(copy => copy.SourceProjectId == project.Id)
                || db.ProjectCopies.Any(copy => copy.TargetProjectId == project.Id),
        };

    /// <summary>
    /// Effective material review state of every in-progress project, computed in SQL with the same rule as
    /// <see cref="ProjectWorkflowRules.EffectiveMaterialReview(ProjectRow)"/>. Callers apply their own scope.
    /// </summary>
    internal static IQueryable<MaterialStateRow> InProgressMaterial(YfDbContext db) =>
        from project in db.Projects.AsNoTracking()
        where project.Status == ProjectStatuses.InProgress
        let latestSupplierFileId = db.Files
            .Where(file => file.ProjectId == project.Id && file.Status == FileStatuses.Available && file.Direction == "S2C"
                && (project.MaterialFileFloor == null || file.Id > project.MaterialFileFloor))
            .Max(file => (ulong?)file.Id)
        select new MaterialStateRow
        {
            ProjectId = project.Id,
            ResponsibleUserId = project.ResponsibleUserId,
            SupplierId = project.SupplierId,
            State = latestSupplierFileId == null
                ? MaterialReviewStatuses.NoMaterial
                : project.MaterialReviewStatus == MaterialReviewStatuses.Returned
                    && project.MaterialReviewFileId == latestSupplierFileId
                    ? MaterialReviewStatuses.Returned
                    : MaterialReviewStatuses.Pending,
        };
}

internal sealed class MaterialStateRow
{
    public ulong ProjectId { get; init; }
    public ulong? ResponsibleUserId { get; init; }
    public ulong SupplierId { get; init; }
    public string State { get; init; } = string.Empty;
}
