using Birko.Validation;
using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Services.EventSourcing;

namespace DraCode.KoboldLair.Agents.Tools
{
    /// <summary>
    /// Tool for managing specifications (create, update, load, list)
    /// </summary>
    public class SpecificationManagementTool : Tool
    {
        private readonly string _projectsPath;
        private readonly Dictionary<string, Specification> _specifications;
        private readonly object _specificationsLock = new object();
        private readonly Func<string, string>? _onSpecificationUpdated;
        private readonly Func<string, string>? _getProjectFolder;
        private readonly Func<string, Task<string?>>? _onProjectLoaded;
        private readonly IValidator<Specification>? _specificationValidator;
        private readonly SpecificationEventService? _eventService;
        private readonly CallerProjects? _projects;

        public SpecificationManagementTool(
            Dictionary<string, Specification> specifications,
            Func<string, string>? onSpecificationUpdated = null,
            Func<string, string>? getProjectFolder = null,
            string? projectsPath = "./projects",
            Func<string, Task<string?>>? onProjectLoaded = null,
            IValidator<Specification>? specificationValidator = null,
            SpecificationEventService? eventService = null,
            CallerProjects? projects = null)
        {
            _specifications = specifications;
            _onSpecificationUpdated = onSpecificationUpdated;
            _getProjectFolder = getProjectFolder;
            _projectsPath = projectsPath ?? "./projects";
            _onProjectLoaded = onProjectLoaded;
            _specificationValidator = specificationValidator;
            _eventService = eventService;
            _projects = projects;
        }

        public override string Name => "manage_specification";

        public override string Description =>
            "Manages project specifications: list all, load existing, create new, or update existing specifications.";

        public override object? InputSchema => new
        {
            type = "object",
            properties = new
            {
                action = new
                {
                    type = "string",
                    description = "Action to perform: 'list', 'load', 'create', or 'update'",
                    @enum = new[] { "list", "load", "create", "update" }
                },
                name = new
                {
                    type = "string",
                    description = "Specification name (required for load, create, update)"
                },
                content = new
                {
                    type = "string",
                    description = "Markdown content (required for create and update)"
                },
                lifecycle_layer = new
                {
                    type = "boolean",
                    description = "create only, required: the person's own answer to whether the new project uses the lifecycle " +
                                  "layer (checker agents, escalation to a person, fix tasks for repeated failures). Never choose it for them"
                }
            },
            required = new[] { "action" }
        };

        public override async Task<string> ExecuteAsync(string workingDirectory, Dictionary<string, object> input, CancellationToken cancellationToken = default)
        {
            if (!input.TryGetValue("action", out var actionObj))
            {
                return "Error: action is required";
            }

            var action = actionObj.ToString()?.ToLower();

            switch (action)
            {
                case "list":
                    return ListSpecifications();
                case "load":
                    return await LoadSpecificationAsync(input, cancellationToken);
                case "create":
                    return await CreateSpecificationAsync(input, cancellationToken);
                case "update":
                    return await UpdateSpecificationAsync(input, cancellationToken);
                default:
                    return $"Error: Unknown action '{action}'";
            }
        }

        /// <summary>
        /// The folder a specification not loaded yet is read from: the caller's project of that name (TASK-360), or null.
        /// Without a caller (a host of its own), the folder of that name under the projects path.
        /// </summary>
        private string? FolderOf(string name) => _projects == null
            ? Path.Combine(_projectsPath, SanitizeProjectName(name))
            : _projects.Find(name)?.Paths.Output is { Length: > 0 } output ? output : null;

        private string ListSpecifications()
        {
            if (_projects != null)
            {
                var own = _projects.All.Where(p => !string.IsNullOrEmpty(p.Paths.Output)
                    && File.Exists(Path.Combine(p.Paths.Output, "specification.md"))).Select(p => $"- {p.Name}").ToList();
                return own.Count == 0 ? "No specifications found." : "Specifications:\n" + string.Join("\n", own);
            }

            if (string.IsNullOrEmpty(_projectsPath))
            {
                return "Error: Projects path is not configured.";
            }

            if (!Directory.Exists(_projectsPath))
            {
                return "No specifications found.";
            }

            // List projects that have specification.md in their folder
            var projectFolders = Directory.GetDirectories(_projectsPath)
                .Where(dir => File.Exists(Path.Combine(dir, "specification.md")))
                .Select(dir => Path.GetFileName(dir))
                .ToList();

            if (projectFolders.Count == 0)
            {
                return "No specifications found.";
            }

            var list = string.Join("\n", projectFolders.Select(f => $"- {f}"));
            return $"Specifications:\n{list}";
        }

        private async Task<string> LoadSpecificationAsync(Dictionary<string, object> input, CancellationToken cancellationToken)
        {
            if (!input.TryGetValue("name", out var nameObj))
            {
                return "Error: name is required for load action";
            }

            var name = nameObj.ToString() ?? "";

            // First check if we have the spec cached with its project folder (under lock)
            Specification? existingSpec = null;
            string? existingFilePath = null;
            lock (_specificationsLock)
            {
                if (_specifications.TryGetValue(name, out existingSpec) && !string.IsNullOrEmpty(existingSpec.FilePath))
                {
                    existingFilePath = existingSpec.FilePath;
                }
            }

            if (existingSpec != null && existingFilePath != null && File.Exists(existingFilePath))
            {
                var content = await File.ReadAllTextAsync(existingFilePath, cancellationToken);
                existingSpec.Content = content;

                // Load features from project folder
                var projectFolder = existingSpec.ProjectFolder ?? Path.GetDirectoryName(existingFilePath) ?? "";
                if (!string.IsNullOrEmpty(projectFolder))
                {
                    await SpecificationService.LoadFeaturesAsync(existingSpec, projectFolder);
                }

                var result = $"✅ Loaded specification '{name}':\n\n{content}\n\nFeatures: {existingSpec.Features.Count}";
                if (!string.IsNullOrEmpty(projectFolder) && _onProjectLoaded != null)
                {
                    var summary = await _onProjectLoaded(projectFolder);
                    if (!string.IsNullOrEmpty(summary))
                        result += $"\n\n{summary}";
                }
                return result;
            }

            // Try consolidated structure: {projectsPath}/{name}/specification.md
            var projectFolder2 = FolderOf(name);
            var specPath = projectFolder2 == null ? null : Path.Combine(projectFolder2, "specification.md");

            if (projectFolder2 == null || !File.Exists(specPath))
            {
                return $"Error: Specification '{name}' not found";
            }

            try
            {
                var content = await File.ReadAllTextAsync(specPath, cancellationToken);
                var spec = new Specification
                {
                    Name = name,
                    FilePath = specPath,
                    ProjectFolder = projectFolder2,
                    Content = content
                };

                lock (_specificationsLock)
                {
                    _specifications[name] = spec;
                }

                // Load features from project folder, and settle the id its history is kept under (TASK-226)
                await SpecificationService.LoadFeaturesAsync(spec, projectFolder2);
                await SpecificationService.EnsureIdAsync(spec, _eventService);

                var result = $"✅ Loaded specification '{name}':\n\n{content}\n\nFeatures: {spec.Features.Count}";
                if (_onProjectLoaded != null)
                {
                    var summary = await _onProjectLoaded(projectFolder2);
                    if (!string.IsNullOrEmpty(summary))
                        result += $"\n\n{summary}";
                }
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"Error loading specification: {ex.Message}";
            }
        }

        /// <summary>
        /// Sanitizes project name for use as directory name
        /// </summary>
        private static string SanitizeProjectName(string projectName)
        {
            var invalidChars = Path.GetInvalidFileNameChars();
            var sanitized = string.Join("_", projectName.Split(invalidChars, StringSplitOptions.RemoveEmptyEntries));
            return sanitized.Trim().Replace(" ", "-").ToLowerInvariant();
        }

        private async Task<string> CreateSpecificationAsync(Dictionary<string, object> input, CancellationToken cancellationToken)
        {
            if (!input.TryGetValue("name", out var nameObj) || !input.TryGetValue("content", out var contentObj))
            {
                return "Error: name and content are required for create action";
            }

            var name = nameObj.ToString() ?? "";
            var content = contentObj.ToString() ?? "";

            // A new project's lifecycle layer is the person's to choose (TASK-211): no answer, no specification yet
            if (ReadBool(input, "lifecycle_layer") is null)
                return "Error: lifecycle_layer is required for create. The user has not answered whether this project uses the " +
                       "lifecycle layer (finished tasks also checked by agents, a task that keeps failing its checks comes to " +
                       "them, repeated failures become fix tasks; recommended: yes). Ask them, and create once they answer.";

            string fullPath;
            string projectFolder;

            // Use callback to get project folder if available
            if (_getProjectFolder != null)
            {
                try
                {
                    projectFolder = _getProjectFolder(name);
                }
                catch (InvalidOperationException ex) // the name is taken
                {
                    return $"Error: {ex.Message}";
                }
                fullPath = Path.Combine(projectFolder, "specification.md");
            }
            else
            {
                if (SpecificationService.NameProblem(name) is { } problem)
                    return $"Error: {problem}";
                // Create project folder directly in projectsPath
                projectFolder = Path.Combine(_projectsPath, SanitizeProjectName(name));
                if (!Directory.Exists(projectFolder))
                {
                    Directory.CreateDirectory(projectFolder);
                }
                fullPath = Path.Combine(projectFolder, "specification.md");
            }

            if (File.Exists(fullPath))
            {
                return $"Error: Specification '{name}' already exists. Use 'update' action instead.";
            }

            try
            {
                var spec = new Specification
                {
                    Name = name,
                    FilePath = fullPath,
                    ProjectFolder = projectFolder,
                    Content = content,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };

                // Validate before persisting
                if (_specificationValidator != null)
                {
                    var validation = _specificationValidator.Validate(spec);
                    if (!validation.IsValid)
                    {
                        var errors = string.Join("; ", validation.Errors.Select(e => $"{e.PropertyName}: {e.Message}"));
                        return $"Error: Specification validation failed — {errors}";
                    }
                }

                SpecificationService.EnsureReadable(projectFolder); // before the text is written (TASK-343)

                // Write file (outside lock to avoid holding lock during I/O)
                await File.WriteAllTextAsync(fullPath, content); // not cancelled: a half-written specification is worse than a late stop

                // The person's lifecycle answer travels with the specification until its project is registered (TASK-211)
                if (ReadBool(input, "lifecycle_layer") is { } lifecycle)
                {
                    spec.LifecycleLayer = lifecycle;
                    await SpecificationService.PersistFeaturesAsync(spec);
                }
                // Its stable id, saved with the sidecar before the project is registered (TASK-226)
                await SpecificationService.EnsureIdAsync(spec, _eventService);

                // Update dictionary under lock
                lock (_specificationsLock)
                {
                    _specifications[name] = spec;
                }

                // Record event sourcing audit trail
                if (_eventService != null)
                {
                    try { await _eventService.RecordSpecificationCreatedAsync(spec.Id, name, content, spec.ProjectId); }
                    catch { /* Event recording is non-critical */ }
                }

                SendMessage("success", $"Specification created: {name}");
                return $"✅ Specification '{name}' created successfully at: {fullPath}";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"Error creating specification: {ex.Message}";
            }
        }

        private static bool? ReadBool(Dictionary<string, object> input, string key) =>
            input.TryGetValue(key, out var value) ? value switch
            {
                bool b => b,
                System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.True } => true,
                System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.False } => false,
                string s when bool.TryParse(s, out var parsed) => parsed,
                _ => null
            } : null;

        private async Task<string> UpdateSpecificationAsync(Dictionary<string, object> input, CancellationToken cancellationToken)
        {
            if (!input.TryGetValue("name", out var nameObj) || !input.TryGetValue("content", out var contentObj))
            {
                return "Error: name and content are required for update action";
            }

            var name = nameObj.ToString() ?? "";
            var content = contentObj.ToString() ?? "";

            // Get existing spec to find its path (read under lock)
            string? fullPath = null;
            string? folder = null;

            lock (_specificationsLock)
            {
                if (_specifications.TryGetValue(name, out var existingSpec) && !string.IsNullOrEmpty(existingSpec.FilePath))
                {
                    fullPath = existingSpec.FilePath;
                    folder = existingSpec.ProjectFolder ?? Path.GetDirectoryName(existingSpec.FilePath);
                }
            }
            
            if (fullPath == null)
            {
                // Try consolidated structure
                var projectFolder = FolderOf(name);
                var specPath = projectFolder == null ? null : Path.Combine(projectFolder, "specification.md");

                if (File.Exists(specPath))
                {
                    fullPath = specPath;
                    folder = projectFolder;
                }
            }

            if (fullPath == null || !File.Exists(fullPath))
            {
                return $"Error: Specification '{name}' does not exist. Use 'create' action instead.";
            }

            try
            {
                // Validate before persisting
                if (_specificationValidator != null)
                {
                    var tempSpec = new Specification
                    {
                        Name = name,
                        FilePath = fullPath,
                        Content = content
                    };
                    var validation = _specificationValidator.Validate(tempSpec);
                    if (!validation.IsValid)
                    {
                        var errors = string.Join("; ", validation.Errors.Select(e => $"{e.PropertyName}: {e.Message}"));
                        return $"Error: Specification validation failed — {errors}";
                    }
                }

                // Alone on the project, and only over the text this session loaded (TASK-244)
                return await SpecificationService.UnderGateAsync(folder ?? Path.GetDirectoryName(fullPath) ?? "",
                    () => SaveUpdateAsync(name, content, fullPath, folder, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"Error updating specification: {ex.Message}";
            }
        }

        /// <summary>
        /// Writes an update under the project's gate (TASK-244). A text that changed on disk since this session loaded it (a
        /// definition written from an answer, a REST edit, another session) is not overwritten: the update is refused, the
        /// session's copy is read again, and the reply carries the current text to redo the change on.
        /// </summary>
        private async Task<string> SaveUpdateAsync(string name, string content, string fullPath, string? folder, CancellationToken cancellationToken)
        {
            Specification? held;
            lock (_specificationsLock)
            {
                _specifications.TryGetValue(name, out held);
            }
            if (held != null && !string.IsNullOrEmpty(held.Content))
            {
                var onDisk = await File.ReadAllTextAsync(fullPath, cancellationToken);
                if (!string.Equals(onDisk, held.Content, StringComparison.Ordinal))
                {
                    await SpecificationService.RefreshAsync(held, held.ProjectFolder ?? folder ?? Path.GetDirectoryName(fullPath) ?? "");
                    return $"Error: specification '{name}' changed since you loaded it (it is now version {held.Version}), so your " +
                           "update was not saved. Its current text is below: make your change on this text and update again.\n\n" + onDisk;
                }
            }

            // A features file that does not parse refuses the update before the text is written (TASK-343)
            SpecificationService.EnsureReadable(held?.ProjectFolder ?? folder ?? Path.GetDirectoryName(fullPath));

            // Write file (outside lock)
            await File.WriteAllTextAsync(fullPath, content); // not cancelled: a half-written specification is worse than a late stop

            // A specification this session has not loaded is read first, so its version and id carry on (TASK-226)
            Specification? loaded = null;
            lock (_specificationsLock)
            {
                _specifications.TryGetValue(name, out loaded);
            }
            if (loaded == null)
            {
                loaded = new Specification { Name = name, FilePath = fullPath, ProjectFolder = folder ?? Path.GetDirectoryName(fullPath) ?? "" };
                await SpecificationService.LoadFeaturesAsync(loaded, loaded.ProjectFolder);
            }
            else
            {
                // The features and version on disk, not the ones held since the load: a feature added meanwhile (over
                // REST, by another session) is kept, and the version goes on from the file's (TASK-244)
                await SpecificationService.LoadFeaturesAsync(loaded, loaded.ProjectFolder ?? folder ?? Path.GetDirectoryName(fullPath) ?? "");
            }
            var previousHash = loaded.ContentHash;
            var historyId = await SpecificationService.EnsureIdAsync(loaded, _eventService);

            // Update spec under lock
            lock (_specificationsLock)
            {
                var spec = _specifications.GetValueOrDefault(name) ?? loaded;

                spec.Content = content;
                spec.UpdatedAt = DateTime.UtcNow;
                spec.IncrementVersion();

                _specifications[name] = spec;
            }

            // The sidecar keeps the new version and hash, so the next change, by any route, records this as its
            // previous one (TASK-226: it kept the old ones, and the history's chain broke)
            Specification saved;
            lock (_specificationsLock)
            {
                saved = _specifications[name];
            }
            await SpecificationService.PersistFeaturesAsync(saved);

            // Record event sourcing audit trail
            if (_eventService != null)
            {
                int specVersion;
                lock (_specificationsLock)
                {
                    specVersion = _specifications[name].Version;
                }
                try { await _eventService.RecordSpecificationUpdatedAsync(historyId, content, previousHash, specVersion); }
                catch { /* Event recording is non-critical */ }
            }

            // Notify that specification was updated (triggers Wyvern reprocessing)
            var when = _onSpecificationUpdated?.Invoke(fullPath);

            SendMessage("success", $"Specification updated: {name}");

            int version;
            lock (_specificationsLock)
            {
                version = _specifications[name].Version;
            }
            return $"✅ Specification '{name}' updated successfully (version {version}).{(when == null ? "" : " " + when)}\n\n" +
                   $"💡 **Tip**: If you want to restart the project from scratch with this new specification, " +
                   $"ask Warden to use `reset_project` to clear all existing analysis, tasks, and workspace.";
        }
    }
}
