using System.Text.Json;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Data.Migrations
{
    /// <summary>
    /// Moves the projects and tasks of a pre-database <c>projects.json</c> into the configured database, through the server's
    /// own repositories (TASK-406): it used to open the SQLite file by itself, so the projects showed only after another
    /// restart, and on another database never.
    /// </summary>
    public class JsonToSqlMigration
    {
        private readonly string _projectsPath;
        private readonly IProjectRepository _projectRepo;
        private readonly ITaskRepository _taskRepo;
        private readonly ILogger? _logger;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        public JsonToSqlMigration(
            string projectsPath,
            IProjectRepository projectRepo,
            ITaskRepository taskRepo,
            ILogger? logger = null)
        {
            _projectsPath = projectsPath;
            _projectRepo = projectRepo;
            _taskRepo = taskRepo;
            _logger = logger;
        }

        private string ProjectsFile => Path.Combine(_projectsPath, "projects.json");

        /// <summary>
        /// Moves the file once: <paramref name="marker"/> is written when everything was moved, and nothing is moved while it
        /// exists. After a failure the next start tries again, and what was moved before is left as it is by then: the ids
        /// kept in <c>&lt;marker&gt;.partial</c> keep a project deleted in between from coming back.
        /// </summary>
        /// <returns>What was moved, or null when there was nothing to do.</returns>
        public async Task<MigrationResult?> RunOnceAsync(string marker)
        {
            if (!File.Exists(ProjectsFile) || File.Exists(marker))
                return null;

            var partial = marker + ".partial";
            var before = File.Exists(partial) ? await File.ReadAllLinesAsync(partial) : [];
            var result = await MigrateAsync(movedBefore: before);
            foreach (var error in result.Errors)
                _logger?.LogWarning("Migration error: {Error}", error);

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(marker))!);
            if (result.Success)
            {
                await File.WriteAllTextAsync(marker,
                    $"Migrated at {DateTime.UtcNow:O} — {result.ProjectsMigrated} projects, {result.TasksMigrated} tasks");
                File.Delete(partial);
            }
            else
            {
                await File.WriteAllLinesAsync(partial, before.Union(result.ProjectIds));
                _logger?.LogWarning("Not all of {File} was moved into the database. The next start tries the rest again; to stop that, create {Marker}",
                    ProjectsFile, marker);
            }
            return result;
        }

        /// <summary>Moves the projects and tasks the database does not hold yet; a record it holds is newer and stays as it is.</summary>
        /// <param name="dryRun">If true, only reports what would be migrated without writing.</param>
        /// <param name="movedBefore">Projects an earlier, partly failed move stored: one that is gone since was deleted.</param>
        /// <returns>Migration result with counts and any errors.</returns>
        public async Task<MigrationResult> MigrateAsync(bool dryRun = false, IReadOnlyCollection<string>? movedBefore = null)
        {
            var result = new MigrationResult();
            if (!File.Exists(ProjectsFile))
            {
                _logger?.LogWarning("No projects.json found at {Path}", ProjectsFile);
                return result;
            }

            List<Project> projects;
            try
            {
                projects = JsonSerializer.Deserialize<List<Project>>(await File.ReadAllTextAsync(ProjectsFile), JsonOptions) ?? [];
            }
            catch (Exception ex)
            {
                result.Errors.Add($"projects.json: {ex.Message}");
                _logger?.LogError(ex, "Failed to read projects.json");
                return result;
            }

            _logger?.LogInformation("Moving {Count} project(s) of projects.json into the database (dryRun: {DryRun})", projects.Count, dryRun);
            foreach (var project in projects)
            {
                if (project == null) continue;
                try
                {
                    ResolveProjectPaths(project);
                    if (_projectRepo.GetById(project.Id) == null)
                    {
                        if (movedBefore?.Contains(project.Id) == true)
                            continue;
                        if (!dryRun)
                            await _projectRepo.AddAsync(project);
                        result.ProjectsMigrated++;
                    }
                    result.ProjectIds.Add(project.Id);
                }
                catch (Exception ex)
                {
                    result.Errors.Add($"Project '{project.Name}': {ex.Message}");
                    _logger?.LogError(ex, "Failed to migrate project {Name}", project.Name);
                    continue; // its tasks wait for it
                }

                foreach (var (areaName, markdown) in project.Paths.TaskFiles)
                    await MigrateTaskFileAsync(project.Id, areaName, markdown, result, dryRun);
            }

            _logger?.LogInformation(
                "Migration complete: {ProjectCount} projects, {TaskCount} tasks migrated. {ErrorCount} errors.",
                result.ProjectsMigrated, result.TasksMigrated, result.Errors.Count);
            return result;
        }

        /// <summary>An area's tasks, from the JSON beside its markdown, else from the markdown; neither there is no error.</summary>
        private async Task MigrateTaskFileAsync(string projectId, string areaName, string markdown, MigrationResult result, bool dryRun)
        {
            var json = Path.ChangeExtension(markdown, ".json");
            var filePath = File.Exists(json) ? json : markdown;
            if (!File.Exists(filePath))
                return;
            try
            {
                var tracker = new TaskTracker();
                if (filePath == json)
                    tracker.LoadFromJsonFile(filePath);
                else
                    tracker.LoadFromFile(filePath);

                foreach (var task in tracker.GetAllTasks())
                {
                    try
                    {
                        if (await _taskRepo.GetByIdAsync(task.Id) != null)
                            continue;
                        if (!dryRun)
                            await _taskRepo.AddTaskAsync(projectId, areaName, task);
                        result.TasksMigrated++;
                    }
                    catch (Exception ex)
                    {
                        result.Errors.Add($"Task '{task.Id}' in {areaName}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                result.Errors.Add($"Task file '{filePath}': {ex.Message}");
                _logger?.LogError(ex, "Failed to migrate task file {Path}", filePath);
            }
        }

        private void ResolveProjectPaths(Project project)
        {
            if (!string.IsNullOrEmpty(project.Paths.Specification))
                project.Paths.Specification = ResolvePath(project.Paths.Specification);
            if (!string.IsNullOrEmpty(project.Paths.Output))
                project.Paths.Output = ResolvePath(project.Paths.Output);
            if (!string.IsNullOrEmpty(project.Paths.Analysis))
                project.Paths.Analysis = ResolvePath(project.Paths.Analysis);

            var resolved = new Dictionary<string, string>();
            foreach (var (area, path) in project.Paths.TaskFiles)
            {
                resolved[area] = ResolvePath(path);
            }
            project.Paths.TaskFiles = resolved;
        }

        private string ResolvePath(string path)
        {
            if (Path.IsPathRooted(path))
                return Path.GetFullPath(path);

            var cleanPath = path.TrimStart('.', '/', '\\');
            return Path.GetFullPath(Path.Combine(_projectsPath, cleanPath));
        }
    }

    /// <summary>
    /// Result of moving projects.json into the database.
    /// </summary>
    public class MigrationResult
    {
        public int ProjectsMigrated { get; set; }
        public int TasksMigrated { get; set; }
        /// <summary>The file's projects that are in the database now, those already there included.</summary>
        public List<string> ProjectIds { get; } = new();
        public List<string> Errors { get; set; } = new();
        public bool Success => Errors.Count == 0;
    }
}
