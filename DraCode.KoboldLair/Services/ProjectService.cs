using Birko.VersionControl.Git;
using System.Text.Json;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Orchestrators;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// Service for managing project lifecycle, from specification creation to wyvern assignment.
    /// Coordinates between Dragon (requirements), wyvern (analysis), and Drake (execution).
    /// </summary>
    public class ProjectService
    {
        /// <summary>
        /// Gets the canonical path with correct capitalization from the filesystem.
        /// On Windows, returns the actual path with proper case. On other platforms, returns the full path.
        /// </summary>
        private static string GetCanonicalPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            var fullPath = Path.GetFullPath(path);

            // On Windows, get the actual case from the filesystem
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    if (Directory.Exists(fullPath))
                    {
                        return new DirectoryInfo(fullPath).FullName;
                    }
                    else if (File.Exists(fullPath))
                    {
                        return new FileInfo(fullPath).FullName;
                    }
                }
                catch
                {
                    // If we can't get the actual case, fall through to return the full path
                }
            }

            return fullPath;
        }
        private readonly IProjectRepository _repository;
        private readonly WyvernFactory _wyvernFactory;
        private readonly ILogger<ProjectService> _logger;
        private readonly GitService _gitService;
        private readonly DrakeFactory? _drakeFactory;
        private readonly ITaskRepository? _taskRepository;
        private readonly SqlPlanRepository? _planRepository;
        private readonly string _projectsPath;

        public ProjectService(
            IProjectRepository repository,
            WyvernFactory wyvernFactory,
            ILogger<ProjectService> logger,
            GitService gitService,
            KoboldLairConfiguration config,
            DrakeFactory? drakeFactory = null,
            ITaskRepository? taskRepository = null,
            SqlPlanRepository? planRepository = null)
        {
            _taskRepository = taskRepository;
            _planRepository = planRepository;
            _repository = repository;
            _wyvernFactory = wyvernFactory;
            // Wyvern builds a feature only as far as its decided ledger on a switched-on project (TASK-214)
            _wyvernFactory.ProjectLifecycle ??= id => _repository.GetById(id)?.LifecycleEnabled ?? false;
            _logger = logger;
            _gitService = gitService;
            // The layer follows the plan's rendering (TASK-213)
            if (drakeFactory != null)
                drakeFactory.AfterPlanRendered = RefreshLifecycleLayerAsync;
            _drakeFactory = drakeFactory;
            // Each Drake gets its project's Wyvern (TASK-225)
            if (drakeFactory != null && drakeFactory.WyvernForProject == null)
                drakeFactory.WyvernForProject = WyvernForProject;
            // An overturned answer to the analyzer's question re-runs the analysis while nothing has started (TASK-208)
            if (drakeFactory != null && drakeFactory.ReanalyzeAfterOverturn == null)
                drakeFactory.ReanalyzeAfterOverturn = ReanalyzeAfterOverturnAsync;
            _projectsPath = config.ProjectsPath ?? "./projects";
        }

        /// <summary>
        /// Gets the configured projects path
        /// </summary>
        public string ProjectsPath => _projectsPath;

        /// <summary>
        /// Gets the git service (null if not configured)
        /// </summary>
        public GitService? GitService => _gitService;

        /// <summary>
        /// Checks if git is enabled for a project (git installed and repository exists)
        /// </summary>
        public async Task<bool> IsGitEnabledAsync(string projectId)
        {
            var project = _repository.GetById(projectId);
            if (project == null || string.IsNullOrEmpty(project.Paths.Output))
                return false;

            if (!await _gitService.IsGitInstalledAsync())
                return false;

            return await _gitService.IsRepositoryAsync(project.Paths.Output);
        }

        /// <summary>
        /// Creates a project folder under ./projects/{sanitized-name}/ and returns the folder path (async version).
        /// This should be called before Dragon saves the specification so files go to the right place.
        /// Also initializes a git repository if git is available.
        /// </summary>
        /// <param name="projectName">Name of the project</param>
        /// <returns>The full path to the project folder</returns>
        /// <exception cref="ArgumentException">The name gives no folder of its own (<see cref="SpecificationService.NameProblem"/>).</exception>
        public async Task<string> CreateProjectFolderAsync(string projectName)
        {
            if (SpecificationService.NameProblem(projectName) is { } problem)
                throw new ArgumentException(problem, nameof(projectName));
            var sanitizedName = SanitizeProjectName(projectName);
            var folder = Path.Combine(_projectsPath, sanitizedName);

            if (!Directory.Exists(folder))
            {
                Directory.CreateDirectory(folder);
                _logger.LogInformation("Created project folder: {Path}", folder);
            }

            // Initialize git repository if git is available
            await InitializeGitRepositoryAsync(folder);

            return folder;
        }

        /// <summary>
        /// Creates a project folder under ./projects/{sanitized-name}/ and returns the folder path.
        /// This should be called before Dragon saves the specification so files go to the right place.
        /// Also initializes a git repository if git is available.
        /// Note: Prefer CreateProjectFolderAsync() for non-blocking operation.
        /// </summary>
        /// <param name="projectName">Name of the project</param>
        /// <returns>The full path to the project folder</returns>
        public string CreateProjectFolder(string projectName)
        {
            return CreateProjectFolderAsync(projectName).ConfigureAwait(false).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Gives the project folder a git repository of its own if git is available, also when the projects path lies inside
        /// another repository (TASK-376). A project that already lives in the outer one is left there: its history and
        /// feature branches are there (<see cref="WarnAboutSharedRepositoriesAsync"/>).
        /// </summary>
        private async Task InitializeGitRepositoryAsync(string projectFolder)
        {
            try
            {
                if (await _gitService.IsGitInstalledAsync())
                {
                    if (await ProjectGit.IsInsideAnotherRepositoryAsync(projectFolder)
                        && (_repository.GetAll().Any(p => IsSameFolder(p.Paths.Output, projectFolder))
                            || await ProjectGit.IsTrackedAsync(projectFolder)))
                    {
                        _logger.LogWarning("{Path} keeps using the git repository around it: its files are already there", projectFolder);
                        return;
                    }

                    var initialized = await _gitService.InitOwnRepositoryAsync(projectFolder, _logger);
                    if (initialized)
                    {
                        _logger.LogInformation("Initialized git repository for project at {Path}", projectFolder);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to initialize git repository at {Path}", projectFolder);
            }
        }

        private static bool IsSameFolder(string? a, string b) =>
            !string.IsNullOrWhiteSpace(a) && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Warns of each project KoboldLair created before TASK-376 inside another git repository: its commits and feature
        /// branches go to that one. Nothing is moved. Returns their names.
        /// </summary>
        public async Task<IReadOnlyList<string>> WarnAboutSharedRepositoriesAsync()
        {
            var shared = new List<string>();
            if (!await _gitService.IsGitInstalledAsync())
                return shared;
            foreach (var project in _repository.GetAll().Where(p => !p.Metadata.ContainsKey("SourcePath")))
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(project.Paths.Output)
                        || !await ProjectGit.IsInsideAnotherRepositoryAsync(project.Paths.Output))
                        continue;
                    shared.Add(project.Name);
                    _logger.LogWarning("Project {Name} has no git repository of its own: its commits and feature branches go to the " +
                                       "repository around {Path}. To separate it, run \"git init -b main\" in that folder while none of its " +
                                       "features is being built; its earlier commits stay in the outer repository", project.Name, project.Paths.Output);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not tell which git repository project {Name} uses", project.Name);
                }
            }
            return shared;
        }

        /// <summary>
        /// Enables a new project's pipeline agents, when it is created (TASK-090) or imported (TASK-355). Nothing enables them
        /// again: a start used to undo a person's choice to switch them off (TASK-377). Provider stays null, which resolves to
        /// the global default per agent.
        /// </summary>
        private static void EnablePipelineAgents(Project project)
        {
            project.Agents.Wyrm.Enabled = true;
            project.Agents.Wyvern.Enabled = true;
            project.Agents.Drake.Enabled = true;
            project.Agents.KoboldPlanner.Enabled = true;
            project.Agents.Kobold.Enabled = true;
        }

        /// <summary>
        /// Registers a new project when Dragon creates a specification.
        /// With consolidated folders, the specification should already be at {projectFolder}/specification.md
        /// </summary>
        /// <param name="lifecycleEnabled">The lifecycle layer switch (TASK-211): on for a new project unless the person said no.</param>
        public Project RegisterProject(string projectName, string specificationPath, string ownerId, bool lifecycleEnabled = true)
        {
            if (string.IsNullOrWhiteSpace(ownerId))
                throw new ArgumentException("A project owner (sub) is required to create a project (FEATURE-019 D8).", nameof(ownerId));

            // Check if project already exists
            var existing = _repository.GetBySpecificationPath(specificationPath);
            if (existing != null)
            {
                _logger.LogWarning("Project already exists for specification: {Path}", specificationPath);
                return existing;
            }

            // Also check by name to avoid duplicates
            var byName = _repository.GetByName(projectName);
            if (byName != null)
            {
                _logger.LogWarning("Project already exists with name: {Name} (ID: {Id})", projectName, byName.Id);
                return byName;
            }

            // Determine the project folder from the specification path
            // Expected: ./projects/{sanitized-name}/specification.md
            var projectFolder = Path.GetDirectoryName(specificationPath) ?? CreateProjectFolder(projectName);

            // Output path is the project folder itself (task files go here)
            // Workspace for generated code is a subfolder (created lazily when first file is written)

            var project = new Project
            {
                Name = projectName,
                OwnerId = ownerId,
                Paths = new ProjectPaths
                {
                    Specification = specificationPath,
                    Output = projectFolder
                },
                Status = ProjectStatus.Prototype,
                // A copy of the specification's stable id, kept in its sidecar (TASK-226)
                Tracking = new ProjectTracking { SpecificationId = StoredSpecificationId(projectFolder) },
                LifecycleEnabled = lifecycleEnabled,
                LifecycleCommits = true // a project KoboldLair creates commits its lifecycle files (TASK-213)
            };

            EnablePipelineAgents(project);

            _repository.Add(project);
            _logger.LogInformation("✨ Registered new project: {ProjectName} (ID: {ProjectId}, Owner: {OwnerId})", projectName, project.Id, ownerId);

            return project;
        }

        /// <summary>
        /// Switches the project's lifecycle layer on or off (TASK-211); its Drakes read it at their next check. False when
        /// no project has <paramref name="projectId"/>.
        /// </summary>
        public async Task<bool> SetLifecycleEnabledAsync(string projectId, bool enabled)
        {
            var project = _repository.GetById(projectId);
            if (project == null)
                return false;
            project.LifecycleEnabled = enabled;
            await _repository.UpdateAsync(project);
            // Switched on: its plan is rendered now, not only at the next save (TASK-212), and its layer added (TASK-213)
            if (enabled)
            {
                if (_drakeFactory != null)
                {
                    try { await _drakeFactory.RenderPlanAsync(project.Id); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Could not render the plan of project {Name}", project.Name); }
                }
                await RefreshLifecycleLayerAsync(project);
            }
            _logger.LogInformation("Lifecycle layer {State} for project {Name} ({Id})", enabled ? "on" : "off", project.Name, project.Id);
            return true;
        }

        /// <summary>
        /// Stores the project's decision-gate overrides (TASK-023): each set knob wins over the server default, an unset one
        /// inherits it. It applies to the next escalation or question; tasks already waiting stay as they are (FEATURE-029
        /// D5). False when no project has that id.
        /// </summary>
        public async Task<bool> SetDecisionGateAsync(string projectId, DecisionGatePolicy overrides)
        {
            var project = _repository.GetById(projectId);
            if (project == null)
                return false;
            project.DecisionGate = overrides.IsEmpty ? null : overrides;
            await _repository.UpdateAsync(project);
            _logger.LogInformation("Decision gate of project {Name} ({Id}) changed", project.Name, project.Id);
            return true;
        }

        /// <summary>Whether KoboldLair commits the project's lifecycle files (TASK-213). False when no project has that id.</summary>
        public async Task<bool> SetLifecycleCommitsAsync(string projectId, bool commits)
        {
            var project = _repository.GetById(projectId);
            if (project == null)
                return false;
            project.LifecycleCommits = commits;
            await _repository.UpdateAsync(project);
            return true;
        }

        /// <summary>
        /// Brings the project's lifecycle layer up to date at its repository root (TASK-213, <see cref="ProjectLayer"/>):
        /// seeds what is missing, re-renders the features and the guide's conventions block, and commits exactly the files
        /// it wrote when the project's <see cref="Project.LifecycleCommits"/> says so. Nothing when the layer is off. A
        /// failure is logged; the change that triggered it goes on.
        /// </summary>
        public async Task RefreshLifecycleLayerAsync(Project project)
        {
            if (!project.LifecycleEnabled)
                return;
            try
            {
                var root = ResolveProjectFolder(project);
                var specPath = project.Paths.Specification;
                // KoboldLair's own folder for the project: the specification's, or (an import before Dragon writes one) its output
                var specFolder = !string.IsNullOrEmpty(specPath) ? Path.GetDirectoryName(Path.GetFullPath(specPath)) :
                    !string.IsNullOrEmpty(project.Paths.Output) ? Path.GetFullPath(project.Paths.Output) : null;
                if (string.IsNullOrEmpty(root) || specFolder == null)
                    return;
                var specification = !string.IsNullOrEmpty(specPath) && File.Exists(specPath) ? await File.ReadAllTextAsync(specPath) : null;
                var spec = new Specification();
                await SpecificationService.LoadFeaturesAsync(spec, specFolder);
                var conventions = await ProjectConventions.LoadAsync(specFolder);
                ClearUnreadableFile(project.Id);
                var sameFolder = string.Equals(Path.GetFullPath(root).TrimEnd('\\', '/'), specFolder.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
                var plan = sameFolder ? "tasks/" : null; // an imported repository is not given a local path

                var written = await ProjectLayer.ApplyAsync(root, project.Name, specification, spec.Features, conventions, plan);
                if (written.Count == 0)
                    return;
                _logger.LogInformation("Lifecycle layer of {Name}: {Count} file(s) written in {Root}", project.Name, written.Count, root);
                if (project.LifecycleCommits && await _gitService.IsRepositoryAsync(root))
                    await _gitService.CommitFilesAsync(root, "docs: the lifecycle layer, by KoboldLair", written, logger: _logger);
            }
            catch (ProjectFileUnreadableException ex)
            {
                // Nothing is rendered from a file that could not be read: its feature folders stay (TASK-343)
                ShowUnreadableFile(project.Id, ex);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not refresh the lifecycle layer of project {Name}", project.Name);
            }
        }

        /// <summary>Shows a features or records file that does not parse as the project's error (TASK-343).</summary>
        private void ShowUnreadableFile(string projectId, ProjectFileUnreadableException ex)
        {
            if (_repository.GetById(projectId) is not { } project || project.Tracking.ErrorMessage == ex.Message)
                return;
            _logger.LogError(ex, "Project {Name}: {Path} cannot be read", project.Name, ex.FilePath);
            project.Tracking.ErrorMessage = ex.Message;
            _repository.Update(project);
        }

        /// <summary>Takes that error off once the project's files read again; any other error stays.</summary>
        private void ClearUnreadableFile(string projectId)
        {
            if (_repository.GetById(projectId) is not { } project ||
                project.Tracking.ErrorMessage?.StartsWith(ProjectFileUnreadableException.MessagePrefix, StringComparison.Ordinal) != true)
                return;
            project.Tracking.ErrorMessage = null;
            _repository.Update(project);
        }

        /// <summary>The sidecar's id for a new project's row, a copy: a sidecar that does not parse registers without it.</summary>
        private string? StoredSpecificationId(string folder)
        {
            try { return SpecificationService.ReadStoredId(folder); }
            catch (ProjectFileUnreadableException ex)
            {
                _logger.LogError(ex, "Registering a project whose {Path} cannot be read", ex.FilePath);
                return null;
            }
        }

        /// <summary>
        /// Mirrors a specification's stable id to its project's row (TASK-226, <c>Project.Tracking.SpecificationId</c>):
        /// the project whose specification it is, by path, else by name. Nothing for a specification no project has yet;
        /// its registration reads the id from the sidecar.
        /// </summary>
        public async Task MirrorSpecificationIdAsync(Specification spec)
        {
            var project = (!string.IsNullOrEmpty(spec.FilePath) ? _repository.GetBySpecificationPath(spec.FilePath) : null)
                          ?? (!string.IsNullOrEmpty(spec.Name) ? _repository.GetByName(spec.Name) : null);
            if (project == null || project.Tracking.SpecificationId == spec.Id)
                return;
            project.Tracking.SpecificationId = spec.Id;
            await _repository.UpdateAsync(project);
        }

        /// <summary>
        /// Sends a project whose specification changed back through Wyrm when it uses the lifecycle layer (TASK-240): Wyrm
        /// takes up New projects, refreshes its lasting records against the new text (retiring what changed, with a
        /// reason, and adding what is new) and its recommendation, and Wyvern then analyses as usual. Returns whether it
        /// did; a project without the layer keeps no records and is re-analysed at once.
        /// </summary>
        public bool RouteChangedSpecificationThroughWyrm(string projectId)
        {
            if (_repository.GetById(projectId) is not { LifecycleEnabled: true } project)
                return false;
            UpdateProjectStatus(project.Id, ProjectStatus.New);
            _logger.LogInformation("Specification of {Name} changed: Wyrm refreshes its records before the re-analysis", project.Name);
            return true;
        }

        /// <summary>
        /// Records a merged feature branch in the CHANGELOG.md at the project's repository root (TASK-216, FEATURE-078 D12;
        /// <see cref="ProjectChangelog"/>), and commits it when <see cref="Project.LifecycleCommits"/> says so. Only with the
        /// lifecycle layer on, for a branch a feature owns, and while the repository is on <paramref name="baseBranch"/>, by
        /// default its own (<see cref="ProjectGit.GetBaseBranchAsync"/>; the entry belongs there). Returns whether an entry was written; a failure is logged and the merge stands.
        /// </summary>
        public async Task<bool> RecordMergeInChangelogAsync(Project project, string branch, string? baseBranch = null)
        {
            if (!project.LifecycleEnabled)
                return false;
            try
            {
                var root = ResolveProjectFolder(project);
                var specPath = project.Paths.Specification;
                // KoboldLair's own folder for the project, where the features are kept (as the layer's refresh finds it)
                var specFolder = !string.IsNullOrEmpty(specPath) ? Path.GetDirectoryName(Path.GetFullPath(specPath)) :
                    !string.IsNullOrEmpty(project.Paths.Output) ? Path.GetFullPath(project.Paths.Output) : null;
                if (string.IsNullOrEmpty(root) || specFolder == null)
                    return false;
                var spec = new Specification();
                await SpecificationService.LoadFeaturesAsync(spec, specFolder);
                var feature = spec.Features.FirstOrDefault(f => string.Equals(f.GitBranch, branch, StringComparison.OrdinalIgnoreCase));
                if (feature == null)
                    return false; // not a feature's branch
                baseBranch ??= await _gitService.GetBaseBranchAsync(root);
                if (await _gitService.GetCurrentBranchAsync(root) is { } current && current != baseBranch)
                {
                    _logger.LogWarning("Changelog of {Name} not updated for {Branch}: the repository is on {Current}, not {Base}",
                        project.Name, branch, current, baseBranch);
                    return false;
                }

                var path = Path.Combine(root, "CHANGELOG.md");
                var before = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
                var tasks = _taskRepository != null ? await _taskRepository.GetByProjectAsync(project.Id) : new List<TaskRecord>();
                var after = ProjectChangelog.Add(before, feature, tasks);
                if (after == before?.Replace("\r\n", "\n"))
                    return false; // already recorded
                await File.WriteAllTextAsync(path, after);
                _logger.LogInformation("Changelog of {Name}: recorded feature {Feature}", project.Name, feature.Name);
                if (project.LifecycleCommits && await _gitService.IsRepositoryAsync(root))
                    await _gitService.CommitFilesAsync(root, $"docs: changelog for {feature.Name}", ["CHANGELOG.md"], logger: _logger);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not record branch {Branch} in the changelog of project {Name}", branch, project.Name);
                return false;
            }
        }

        /// <summary>
        /// Assigns a Wyvern to a project for specification analysis.
        /// Uses project-specific provider/model settings for both Wyvern and Wyrm if configured.
        /// </summary>
        /// <summary>
        /// The project's own Wyvern for its Drakes (TASK-225): the one registered, or a new one with the project's provider
        /// settings, which loads the saved analysis itself. Unlike <see cref="AssignWyvernAsync"/>, it never changes the
        /// project's status. Null when the project is unknown or the Wyvern cannot be created (logged).
        /// </summary>
        public Wyvern? WyvernForProject(string projectId)
        {
            var project = _repository.GetById(projectId);
            if (project == null)
                return null;
            try
            {
                return GetOwnWyvern(project) ?? CreateWyvernFor(project);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not get the Wyvern of project {ProjectName} for its Drakes", project.Name);
                return null;
            }
        }

        /// <summary>A new Wyvern for the project, with its project-specific provider and model settings.</summary>
        private Wyvern CreateWyvernFor(Project project) =>
            _wyvernFactory.CreateWyvern(
                project.Name,
                project.Paths.Specification,
                project.Paths.Output,
                _repository.GetProjectProvider(project.Id, "wyvern"),
                _repository.GetProjectModel(project.Id, "wyvern"),
                projectId: project.Id,
                // An imported project's source: what Wyvern scans, and the repository its feature branches belong in
                workspaceScanPath: ProjectWorkspace.ImportedSource(project),
                featureBranches: ProjectWorkspace.HasFeatureBranches(project));

        public async Task<Wyvern> AssignWyvernAsync(string projectId)
        {
            var project = _repository.GetById(projectId);
            if (project == null)
            {
                throw new InvalidOperationException($"Project not found: {projectId}");
            }

            var existingWyvern = GetOwnWyvern(project);
            if (project.Status != ProjectStatus.New)
            {
                _logger.LogWarning("Project {ProjectId} already has status {Status}, skipping Wyvern assignment", projectId, project.Status);
                if (existingWyvern != null)
                {
                    return existingWyvern;
                }
            }

            try
            {
                var wyvern = CreateWyvernFor(project);

                // Update project
                project.Tracking.WyvernId = project.Id; // one Wyvern a project; its name may be longer than the column (TASK-403)
                project.Status = ProjectStatus.WyrmAssigned;
                _repository.Update(project);

                _logger.LogInformation("🐉 Assigned wyvern to project: {ProjectName}", project.Name);

                return wyvern;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to assign Wyvern to project: {ProjectId}", projectId);
                project.Status = ProjectStatus.Failed;
                project.Tracking.ErrorMessage = $"Wyvern assignment failed: {ex.Message}";
                _repository.Update(project);
                throw;
            }
        }

        /// <summary>
        /// The Wyvern registered under the project's name, or null. Wyverns are keyed by name, so one created for another
        /// project with the same name (a deleted one) is stale: it is removed rather than returned, or its tasks would
        /// carry the other project's id.
        /// </summary>
        private Wyvern? GetOwnWyvern(Project project)
        {
            var wyvern = _wyvernFactory.GetWyvern(project.Name);
            if (wyvern == null || wyvern.ProjectId == null || wyvern.ProjectId == project.Id)
                return wyvern;

            _logger.LogWarning("Removing stale Wyvern '{Name}' left by project {OldId}; project {ProjectId} gets its own",
                project.Name, wyvern.ProjectId, project.Id);
            _wyvernFactory.RemoveWyvern(project.Name);
            return null;
        }

        /// <summary>
        /// Removes the project's Drakes and its Wyvern from the factories. Returns how many Drakes were removed and whether
        /// a Wyvern was. A Wyvern found by name but created for another project is left alone.
        /// </summary>
        public (int Drakes, bool Wyvern) ReleaseAgents(Project project)
        {
            var drakes = _drakeFactory?.RemoveAllDrakesForProject(project.Id) ?? 0;
            var own = _wyvernFactory.GetWyvern(project.Name);
            var wyvern = own != null && (own.ProjectId == null || own.ProjectId == project.Id)
                && _wyvernFactory.RemoveWyvern(project.Name);
            return (drakes, wyvern);
        }

        /// <summary>
        /// Loads the project's specification with its features (the <c>specification.features.json</c> sidecar beside
        /// it) for Wyvern, or <c>null</c> when the specification file does not exist.
        /// </summary>
        public static async Task<Specification?> LoadSpecificationForAnalysisAsync(Project project)
        {
            var specPath = project.Paths.Specification;
            if (string.IsNullOrWhiteSpace(specPath) || !File.Exists(specPath))
                return null;

            var folder = Path.GetDirectoryName(Path.GetFullPath(specPath)) ?? string.Empty;
            var spec = new Specification
            {
                Name = project.Name,
                FilePath = specPath,
                ProjectFolder = folder,
                Content = await File.ReadAllTextAsync(specPath)
            };
            await SpecificationService.LoadFeaturesAsync(spec, folder);
            return spec;
        }

        /// <summary>
        /// Runs Wyvern analysis on a project's specification.
        /// Only sets status to Analyzed if Wyrm is enabled and all areas have tasks assigned.
        /// If some areas fail, they are stored as pending areas for reprocessing on subsequent runs.
        /// </summary>
        /// <summary>
        /// Whether the project's analysis waits on a person: one of the analyzer's questions is still open (TASK-170). The
        /// analysis service leaves such a project until it is answered. On a project with the lifecycle layer, a feature not yet
        /// analysed whose ledger still holds a proposed decision holds it too (TASK-214): the person decides before it is planned.
        /// </summary>
        public async Task<bool> AnalysisWaitsOnPersonAsync(string projectId)
        {
            if (_drakeFactory != null && await _drakeFactory.ProjectWaitsOnPersonAsync(projectId))
                return true;
            return await FeaturesAwaitDecisionsAsync(projectId);
        }

        /// <summary>
        /// Whether a switched-on project has a Ready feature with an undecided decision (TASK-214). True too when
        /// its features file does not parse, shown as the project's error: what waits on the person cannot be told, and one
        /// project's file never stops the others' cycle (TASK-343).
        /// </summary>
        public async Task<bool> FeaturesAwaitDecisionsAsync(string projectId)
        {
            var project = _repository.GetById(projectId);
            if (project is not { LifecycleEnabled: true } || string.IsNullOrEmpty(project.Paths.Specification))
                return false;
            var folder = Path.GetDirectoryName(Path.GetFullPath(project.Paths.Specification));
            if (folder == null || !Directory.Exists(folder))
                return false;
            var spec = new Specification { Name = project.Name, FilePath = project.Paths.Specification };
            try
            {
                await SpecificationService.LoadFeaturesAsync(spec, folder);
            }
            catch (ProjectFileUnreadableException ex)
            {
                ShowUnreadableFile(projectId, ex);
                return true;
            }
            ClearUnreadableFile(projectId);
            // A Draft one is not analysed at all, so it holds nothing up (TASK-381)
            return spec.Features.Any(f => f.Status == FeatureStatus.Ready
                                          && f.Decisions.Any(d => d.State == FeatureDecisionState.Proposed));
        }

        /// <summary>
        /// Analyses a project, or the areas an earlier analysis left. Cancelled while its model works, it changes nothing and
        /// throws <see cref="OperationCanceledException"/>: the project still waits for its analysis (TASK-388).
        /// </summary>
        public async Task<WyvernAnalysis> AnalyzeProjectAsync(string projectId, CancellationToken cancellationToken = default)
        {
            var project = _repository.GetById(projectId);
            if (project == null)
            {
                throw new InvalidOperationException($"Project not found: {projectId}");
            }

            var wyvern = GetOwnWyvern(project);
            if (wyvern == null)
            {
                // Wyvern may have been lost after server restart - re-assign it
                _logger.LogWarning("🔄 Wyvern not found for project {ProjectName}, re-assigning...", project.Name);
                wyvern = await AssignWyvernAsync(project.Id);
            }

            _analysing[project.Id] = false;
            try
            {
                // Determine if we're reprocessing pending areas or doing full analysis
                var isReprocessing = project.Tracking.PendingAreas.Count > 0;
                var areasToProcess = isReprocessing ? project.Tracking.PendingAreas : null;

                WyvernAnalysis analysis;

                if (!isReprocessing)
                {
                    _logger.LogInformation("🔍 Starting wyvern analysis for project: {ProjectName}", project.Name);

                    // Load Wyrm recommendations if they exist
                    WyrmRecommendation? wyrmRecommendation = null;
                    var wyrmRecommendationPath = Path.Combine(project.Paths.Output, "wyrm-recommendation.json");
                    if (File.Exists(wyrmRecommendationPath))
                    {
                        try
                        {
                            var wyrmJson = await File.ReadAllTextAsync(wyrmRecommendationPath);
                            wyrmRecommendation = System.Text.Json.JsonSerializer.Deserialize<WyrmRecommendation>(wyrmJson, new System.Text.Json.JsonSerializerOptions
                            {
                                PropertyNameCaseInsensitive = true,
                                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
                            });
                            
                            _logger.LogInformation("📖 Loaded Wyrm recommendations for project: {ProjectName}", project.Name);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to load Wyrm recommendations, proceeding without them");
                        }
                    }

                    // The analyzer's questions (TASK-170, FEATURE-078 D26): one round per analysis, counted from the last
                    // finished one, so a changed specification asks afresh. An open round holds the analysis; an
                    // answered one is passed in, and that analysis may not ask again.
                    var round = _drakeFactory == null
                        ? (IReadOnlyList<PendingDecision>)Array.Empty<PendingDecision>()
                        : await _drakeFactory.ProjectQuestionsAsync(project.Id, project.Timestamps.AnalyzedAt ?? DateTime.MinValue);
                    if (round.Any(d => !d.IsResolved))
                    {
                        _logger.LogInformation("⏸️ Analysis of {ProjectName} waits on a person's answer", project.Name);
                        return wyvern.Analysis ?? new WyvernAnalysis { ProjectName = project.Name };
                    }
                    var answers = round
                        .Select(d => (PendingDecisionNotification.QuestionText(d),
                            d.ResolutionKind == PendingDecisionResolution.TimedOut ? "(no answer — decide yourself)" : d.Resolution ?? ""))
                        .ToList();
                    var mayAsk = round.Count == 0 && _drakeFactory?.CanAskForProject(project.Id) == true;

                    // Run full analysis with optional Wyrm recommendations
                    var specification = await LoadSpecificationForAnalysisAsync(project);
                    analysis = await wyvern.AnalyzeProjectAsync(specification, wyrmRecommendation, answers, mayAsk, cancellationToken);

                    if (analysis.Questions.Count > 0)
                    {
                        var asked = await _drakeFactory!.AskProjectQuestionsAsync(project.Id, analysis.Questions.Select(q =>
                            new AskHumanQuestion(q.Question, q.Options.ToArray(), q.AllowFreeText ?? q.Options.Count == 0, q.Context,
                                q.Recommended, q.RecommendedBecause)));
                        if (asked.Count > 0)
                        {
                            _logger.LogInformation("❓ Analysis of {ProjectName} asks {Count} question(s); it waits for the answers",
                                project.Name, asked.Count);
                            project.Timestamps.LastProcessedAt = DateTime.UtcNow;
                            _repository.Update(project);
                            return analysis;
                        }
                        // Asking failed after all: plan without asking
                        analysis = await wyvern.AnalyzeProjectAsync(specification, wyrmRecommendation, answers, mayAsk: false, cancellationToken);
                    }

                    // Save analysis report (simplified name - project folder provides context)
                    var analysisReportPath = Path.Combine(project.Paths.Output, "analysis.md");
                    var report = wyvern.GenerateReport();
                    await File.WriteAllTextAsync(analysisReportPath, report);
                    project.Paths.Analysis = analysisReportPath;
                }
                else
                {
                    _logger.LogInformation("🔄 Reprocessing {Count} pending area(s) for project: {ProjectName}",
                        project.Tracking.PendingAreas.Count, project.Name);

                    // For reprocessing, we need the existing analysis
                    analysis = wyvern.Analysis ?? await wyvern.AnalyzeProjectAsync(await LoadSpecificationForAnalysisAsync(project),
                        cancellationToken: cancellationToken);
                }

                // Create tasks (process only pending areas if reprocessing)
                // Always merge into the existing task files: a re-analysis adds work, it does not drop earlier areas
                var (taskFiles, failedAreas) = await wyvern.CreateTasksAsync(
                    areasToProcess,
                    project.Paths.TaskFiles
                );

                // Compute content hash for change detection
                var specContent = await File.ReadAllTextAsync(project.Paths.Specification);
                var contentHash = ComputeContentHash(specContent);

                // Get all areas from analysis
                var allAreas = wyvern.GetAllAreaNames();

                // Determine which areas still need processing
                var areasWithTasks = taskFiles.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var pendingAreas = allAreas
                    .Where(a => !areasWithTasks.Contains(a) && !wyvern.AreasWithoutNewTasks.Contains(a))
                    .Concat(failedAreas)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // Update project fields
                project.Timestamps.LastProcessedAt = DateTime.UtcNow;
                project.Tracking.LastProcessedContentHash = contentHash;
                project.Paths.TaskFiles = taskFiles;
                project.Tracking.PendingAreas = pendingAreas;

                // Determine final status:
                // - Set to Analyzed once all areas have tasks, whether or not Wyrm is on (TASK-377: with Wyrm off a whole
                //   analysis was made again every cycle)
                // - Otherwise keep as WyrmAssigned for reprocessing on next cycle
                var allAreasComplete = pendingAreas.Count == 0;

                // Clear any previous error state when analysis succeeds
                if (project.Status == ProjectStatus.Failed)
                {
                    _logger.LogInformation("🔄 Project {ProjectName} transitioning from Failed to active state", project.Name);
                    project.Tracking.ErrorMessage = null;
                }

                lock (_statusGate)
                {
                    if (_analysing.GetValueOrDefault(project.Id))
                    {
                        // The specification changed while it was analysed (TASK-385): the change is analysed next, whole
                        project.Status = ProjectStatus.SpecificationModified;
                        project.Tracking.PendingAreas = [];
                        project.Timestamps.AnalyzedAt = DateTime.UtcNow;
                        _logger.LogInformation("📝 The specification of {ProjectName} changed during its analysis; it is analysed again", project.Name);
                    }
                    else if (allAreasComplete)
                    {
                        project.Status = ProjectStatus.Analyzed;
                        project.Timestamps.AnalyzedAt = DateTime.UtcNow;
                        _logger.LogInformation("✅ Wyvern analysis completed for project: {ProjectName}. Tasks: {TaskCount}, Areas: {AreaCount}",
                            project.Name, analysis.TotalTasks, allAreas.Count);
                    }
                    else
                    {
                        // Keep as WyrmAssigned - will be reprocessed on next service cycle
                        project.Status = ProjectStatus.WyrmAssigned;

                        _logger.LogInformation("⏸️ Wyvern analysis partial for project: {ProjectName}. {PendingCount}/{TotalCount} area(s) pending reprocessing.",
                            project.Name, pendingAreas.Count, allAreas.Count);
                    }

                    _repository.Update(project);
                }

                return analysis;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation("Wyvern analysis of {ProjectName} was stopped; it is made again after the restart", project.Name);
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Wyvern analysis failed for project: {ProjectId}", projectId);
                project.Status = ProjectStatus.Failed;
                project.Tracking.ErrorMessage = $"Analysis failed: {ex.Message}";
                _repository.Update(project);
                throw;
            }
            finally
            {
                _analysing.TryRemove(project.Id, out _);
            }
        }

        // The projects being analysed, and whether their specification changed meanwhile (TASK-385)
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _analysing = new();
        // A status set by work that ran for a while never overwrites one set meanwhile (TASK-385)
        private readonly object _statusGate = new();

        /// <summary>
        /// Moves the project on only when it is still as the caller last saw it (TASK-385): a specification changed meanwhile
        /// has sent it back to be analysed, and that stands. Returns whether it moved.
        /// </summary>
        public bool TryMoveStatus(string projectId, ProjectStatus from, ProjectStatus to)
        {
            lock (_statusGate)
            {
                if (_repository.GetById(projectId) is not { } project || project.Status != from)
                    return false;
                UpdateProjectStatus(projectId, to);
                return true;
            }
        }

        /// <summary>
        /// Whether the verification started at that moment is still the project's (TASK-385): not after a changed
        /// specification, a skip, a retry or a reopened task.
        /// </summary>
        public bool IsBeingVerified(string projectId, DateTime? startedAt) =>
            _repository.GetById(projectId) is { Status: ProjectStatus.AwaitingVerification } project
            && project.VerificationStartedAt == startedAt;

        /// <summary>Ends that verification with the status it gives the project, if it is still the project's. Returns whether it was.</summary>
        public bool TryEndVerification(string projectId, DateTime? startedAt, ProjectStatus status)
        {
            lock (_statusGate)
                return IsBeingVerified(projectId, startedAt) && TryMoveStatus(projectId, ProjectStatus.AwaitingVerification, status);
        }

        /// <summary>How the error message of a project whose verification gave up starts.</summary>
        public const string VerificationGaveUpPrefix = "Verification gave up: ";

        /// <summary>
        /// Has the project verified again from the start: one awaiting its verification, or one failed because its
        /// verification gave up (TASK-397), whose report asks for this once the cause is fixed. Returns whether it will be.
        /// </summary>
        public bool RetryVerification(string projectId)
        {
            lock (_statusGate)
            {
                if (_repository.GetById(projectId) is not { } project)
                    return false;
                var gaveUp = project.Status == ProjectStatus.Failed
                    && project.Tracking.ErrorMessage?.StartsWith(VerificationGaveUpPrefix, StringComparison.Ordinal) == true;
                if (project.Status != ProjectStatus.AwaitingVerification && !gaveUp)
                    return false;

                if (gaveUp)
                    project.Tracking.ErrorMessage = null;
                project.Status = ProjectStatus.AwaitingVerification;
                project.VerificationStatus = VerificationStatus.NotStarted;
                project.VerificationStartedAt = null;
                project.VerificationCompletedAt = null;
                project.VerificationReport = null;
                project.VerificationChecks.Clear();
                _repository.Update(project);
                return true;
            }
        }

        /// <summary>
        /// Updates a project in the repository (persists changes to disk).
        /// </summary>
        public void UpdateProject(Project project)
        {
            _repository.Update(project);
        }

        /// <summary>
        /// Updates project status
        /// </summary>
        public void UpdateProjectStatus(string projectId, ProjectStatus status, string? errorMessage = null)
        {
            var project = _repository.GetById(projectId);
            if (project == null)
            {
                throw new InvalidOperationException($"Project not found: {projectId}");
            }

            project.Status = status;
            if (errorMessage != null)
            {
                project.Tracking.ErrorMessage = errorMessage;
            }

            _repository.Update(project);
            _logger.LogInformation("Updated project {ProjectId} status to {Status}", projectId, status);
        }

        /// <summary>
        /// Updates the execution state of a project with validation
        /// </summary>
        /// <param name="projectId">Project ID or name</param>
        /// <param name="state">New execution state</param>
        /// <returns>True if state was updated successfully, false if validation failed</returns>
        public bool SetExecutionState(string projectId, ProjectExecutionState state)
        {
            var project = _repository.GetById(projectId) ?? _repository.GetByName(projectId);
            if (project == null)
            {
                _logger.LogWarning("Cannot set execution state: Project not found: {ProjectId}", projectId);
                return false;
            }

            // Validate state transition
            var currentState = project.ExecutionState;

            // Cancelled is final (TASK-074): it can be neither resumed nor paused or suspended again
            if (currentState == ProjectExecutionState.Cancelled && state != ProjectExecutionState.Cancelled)
            {
                _logger.LogWarning("Cannot move cancelled project {ProjectName} to {State}", project.Name, state);
                return false;
            }

            // Cannot pause/suspend completed or failed projects
            if ((project.Status == ProjectStatus.Completed || project.Status == ProjectStatus.Failed) &&
                (state == ProjectExecutionState.Paused || state == ProjectExecutionState.Suspended))
            {
                _logger.LogWarning("Cannot pause/suspend project {ProjectName} with status {Status}", 
                    project.Name, project.Status);
                return false;
            }

            project.ExecutionState = state;
            _repository.Update(project);
            
            _logger.LogInformation("Updated project {ProjectName} execution state: {OldState} → {NewState}", 
                project.Name, currentState, state);
            
            return true;
        }

        /// <summary>
        /// Gets the current execution state of a project
        /// </summary>
        /// <param name="projectId">Project ID or name</param>
        /// <returns>Current execution state, or null if project not found</returns>
        public ProjectExecutionState? GetExecutionState(string projectId)
        {
            var project = _repository.GetById(projectId) ?? _repository.GetByName(projectId);
            return project?.ExecutionState;
        }


        /// <summary>
        /// Resets a failed project so Wyvern analysis can be retried.
        /// Clears the error message and sets status back to New for reprocessing.
        /// </summary>
        /// <param name="projectId">Project ID or name</param>
        /// <returns>True if retry was initiated successfully</returns>
        public bool RetryAnalysis(string projectId)
        {
            var project = _repository.GetById(projectId) ?? _repository.GetByName(projectId);
            if (project == null)
            {
                _logger.LogWarning("Cannot retry analysis - project not found: {ProjectId}", projectId);
                return false;
            }

            if (project.Status != ProjectStatus.Failed)
            {
                _logger.LogWarning("Cannot retry analysis for project {ProjectName} - status is {Status}, not Failed",
                    project.Name, project.Status);
                return false;
            }

            // Stop any running Drakes (so Kobolds don't continue) and clear the Wyvern so it gets recreated
            var (removedCount, _) = ReleaseAgents(project);
            if (removedCount > 0)
            {
                _logger.LogInformation("🛑 Stopped {Count} Drake(s) for project '{ProjectName}' before retry",
                    removedCount, project.Name);
            }
            project.Tracking.WyvernId = null;

            // Reset project state
            project.Status = ProjectStatus.New;
            project.Tracking.ErrorMessage = null;
            project.Tracking.PendingAreas.Clear();
            project.Timestamps.UpdatedAt = DateTime.UtcNow;

            _repository.Update(project);
            _logger.LogInformation("🔄 Retry initiated for project '{ProjectName}' - reset to New status", project.Name);

            return true;
        }

        /// <summary>Public previews (TASK-143); a deleted project's preview is removed through it. Null in hosts without them.</summary>
        public PreviewService? Previews { get; set; }

        /// <summary>The decision store; a deleted project's decisions go with it (TASK-167). Set by the host.</summary>
        public Data.Repositories.Sql.SqlPendingDecisionRepository? Decisions { get; set; }

        /// <summary>Dragon's saved conversations; a deleted or reset project's goes with it (TASK-368). Set by the host.</summary>
        public Data.Repositories.Sql.SqlHistoryRepository? History { get; set; }

        /// <summary>
        /// Raised while a project is deleted or reset, before its stored data goes: who holds some of it in memory lets go, so
        /// it is not written back.
        /// </summary>
        public event Action<ProjectCleared>? Cleared;

        /// <summary>Drops a deleted or reset project's conversation, in open sessions and in the store. False when it could not.</summary>
        private async Task<bool> ClearConversationAsync(Project project, bool deleted, bool keepHistory)
        {
            Cleared?.Invoke(new ProjectCleared(project, deleted, keepHistory));
            if (keepHistory || History == null || string.IsNullOrEmpty(project.Paths.Output))
                return true;
            try
            {
                await History.DeleteHistoryAsync(project.Paths.Output);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not remove the Dragon conversation of {Project}", project.Name);
                return false;
            }
        }

        /// <summary>
        /// Permanently deletes a cancelled project: its registry row, its task and plan rows, and — when
        /// <paramref name="deleteFiles"/> — its folder under the projects path. A folder outside the projects path (an
        /// imported project's source) is never deleted. The message says what was removed and what could not be.
        /// A project in any other execution state is refused (TASK-074): Warden's tool and the REST endpoint both
        /// delete through here.
        /// </summary>
        public async Task<ProjectDeletionResult> DeleteProjectAsync(string projectId, bool deleteFiles)
        {
            var project = _repository.GetById(projectId);
            if (project == null)
                return new ProjectDeletionResult(ProjectDeletionOutcome.NotFound, $"Project '{projectId}' not found.");
            if (project.ExecutionState != ProjectExecutionState.Cancelled)
                return new ProjectDeletionResult(ProjectDeletionOutcome.NotCancelled,
                    $"its execution state is {project.ExecutionState}; only a cancelled project can be deleted, so cancel it first");

            var notes = new List<string>();
            // Deleting a project unpublishes its preview (TASK-143): nobody is left to answer its reminder
            if (project.Preview != null && Previews != null)
            {
                try
                {
                    await Previews.RemoveAsync(project);
                    notes.Add("unpublished its preview");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not remove the preview of {Project}", project.Name);
                    notes.Add("could not remove its preview files");
                }
            }
            var (drakes, wyvern) = ReleaseAgents(project);
            if (drakes > 0 || wyvern)
                notes.Add($"stopped {drakes} Drake(s){(wyvern ? " and its Wyvern" : "")}");
            if (Decisions != null)
            {
                try
                {
                    var removed = await Decisions.DeleteForProjectAsync(project.Id);
                    if (removed > 0)
                        notes.Add($"removed its {removed} decision(s)");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not remove the decisions of {Project}", project.Name);
                    notes.Add("could not remove its decisions");
                }
            }

            if (!await ClearConversationAsync(project, deleted: true, keepHistory: false))
                notes.Add("could not remove its Dragon conversation");

            if (deleteFiles)
            {
                var folder = GetOwnedProjectFolder(project);
                if (folder == null)
                {
                    notes.Add("no project folder inside the projects path — nothing deleted on disk");
                }
                else
                {
                    try
                    {
                        DeleteDirectory(folder);
                        notes.Add($"deleted {folder}");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to delete project files for {Project}", project.Name);
                        notes.Add($"⚠ could not delete {folder} ({ex.Message}) — remove it by hand");
                    }
                }
            }

            var (tasks, plans) = await DeleteTaskAndPlanRowsAsync(projectId);
            if (tasks is { } removedTasks)
                notes.Add($"{removedTasks} task(s) removed");
            if (plans is { } removedPlans)
                notes.Add($"{removedPlans} plan(s) removed");

            await _repository.DeleteAsync(projectId);
            _logger.LogInformation("Project {Name} ({Id}) deleted: {Notes}", project.Name, projectId, string.Join("; ", notes));
            return new ProjectDeletionResult(ProjectDeletionOutcome.Deleted, string.Join("; ", notes));
        }

        /// <summary>
        /// Removes the project's tasks and plans from the database, for a deletion and a reset (TASK-375). Returns how many
        /// of each; null for a store this host has not.
        /// </summary>
        private async Task<(int? Tasks, int? Plans)> DeleteTaskAndPlanRowsAsync(string projectId)
        {
            int? removedTasks = null, removedPlans = null;
            if (_taskRepository != null)
            {
                var tasks = await _taskRepository.GetByProjectAsync(projectId);
                foreach (var task in tasks)
                    await _taskRepository.DeleteTaskAsync(task.Id);
                removedTasks = tasks.Count;
            }

            if (_planRepository != null)
            {
                var plans = await _planRepository.GetPlansForProjectAsync(projectId);
                foreach (var plan in plans)
                    await _planRepository.DeletePlanAsync(projectId, plan.TaskId);
                removedPlans = plans.Count;
            }
            return (removedTasks, removedPlans);
        }

        /// <summary>
        /// Puts the features back to where no task was planned for them (TASK-375): Ready again when they were being built or
        /// built, without their tasks and branch; their text, decision ledger and the specification's id and version stay.
        /// Returns how many features there are. A file that does not parse throws and is left as it is.
        /// </summary>
        private static async Task<int> ResetFeaturesAsync(Project project, string folder)
        {
            if (!File.Exists(Path.Combine(folder, "specification.features.json")))
                return 0;
            var spec = new Specification { Name = project.Name, FilePath = project.Paths.Specification, ProjectFolder = folder };
            return await SpecificationService.EditAsync(spec, async () =>
            {
                foreach (var feature in spec.Features)
                {
                    if (feature.Status is FeatureStatus.AssignedToWyvern or FeatureStatus.InProgress or FeatureStatus.Completed)
                    {
                        feature.Status = FeatureStatus.Ready;
                        feature.UpdatedAt = DateTime.UtcNow;
                    }
                    feature.TaskIds.Clear();
                    feature.GitBranch = null;
                }
                await SpecificationService.PersistFeaturesAsync(spec);
                return spec.Features.Count;
            });
        }

        /// <summary>
        /// The project's own folder under the projects path, or null when it has none there
        /// </summary>
        private string? GetOwnedProjectFolder(Project project)
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_projectsPath)) + Path.DirectorySeparatorChar;
            var candidates = new[]
            {
                string.IsNullOrWhiteSpace(project.Paths.Specification)
                    ? null
                    : Path.GetDirectoryName(Path.GetFullPath(project.Paths.Specification)),
                Path.Combine(root, SpecificationService.SanitizeProjectName(project.Name))
            };

            return candidates
                .Where(c => !string.IsNullOrEmpty(c))
                .Select(c => Path.GetFullPath(c!))
                .FirstOrDefault(c => c.StartsWith(root, StringComparison.OrdinalIgnoreCase) && Directory.Exists(c));
        }

        /// <summary>
        /// Deletes a folder recursively, clearing read-only attributes first (git leaves its object files read-only)
        /// </summary>
        private static void DeleteDirectory(string folder)
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(folder, recursive: true);
        }

        /// <summary>
        /// The person overturned an agent's answer to one of the analyzer's questions (TASK-208, FEATURE-078 D21). While
        /// no task has started (every task still Unassigned), the analysis runs again: the project's Drakes stop, its task
        /// files, task rows and analysis go, and it returns to Wyvern's queue with no analysis time, so the next analysis
        /// reads every answered question of the project (the person's answer in place of the agent's) and asks none.
        /// Returns null when it did so; otherwise the number of tasks already started, and nothing is changed.
        /// </summary>
        public async Task<int?> ReanalyzeAfterOverturnAsync(string projectId)
        {
            var project = _repository.GetById(projectId);
            if (project == null)
                return 0;

            var tasks = new List<TaskRecord>();
            if (_taskRepository != null)
                tasks.AddRange(await _taskRepository.GetByProjectAsync(projectId));
            foreach (var filePath in project.Paths.TaskFiles.Values)
            {
                var tracker = new TaskTracker();
                tracker.LoadFromFile(filePath);
                tasks.AddRange(tracker.GetAllTasks().Where(t => tasks.All(known => known.Id != t.Id)));
            }
            var started = tasks.Count(t => t.Status != Models.Tasks.TaskStatus.Unassigned);
            if (started > 0)
            {
                _logger.LogInformation("Overturned answer on {ProjectName} recorded: {Started} task(s) already started, no re-analysis",
                    project.Name, started);
                return started;
            }

            ReleaseAgents(project);
            project.Tracking.WyvernId = null;
            foreach (var filePath in project.Paths.TaskFiles.Values)
            {
                foreach (var path in new[] { filePath, Path.ChangeExtension(filePath, ".json") })
                {
                    try { if (File.Exists(path)) File.Delete(path); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Could not delete task file {Path}", path); }
                }
            }
            if (_taskRepository != null)
                foreach (var task in tasks)
                    await _taskRepository.DeleteTaskAsync(task.Id);

            project.Paths.TaskFiles.Clear();
            project.Tracking.PendingAreas.Clear();
            project.Tracking.ErrorMessage = null;
            project.Timestamps.AnalyzedAt = null;
            project.Timestamps.UpdatedAt = DateTime.UtcNow;
            project.Status = ProjectStatus.WyrmAssigned;
            _repository.Update(project);
            _logger.LogInformation("🔄 {ProjectName}: a person overturned an answer to the analyzer's question; analyzing again",
                project.Name);
            return null;
        }

        /// <summary>
        /// Resets a project to its initial state (Prototype) so it can be reprocessed from the beginning.
        /// Stops all active agents, clears analysis/tasks/plans/workspace, their rows and the decisions of those tasks
        /// (TASK-375), and preserves the project registration, the specification with its features and their decisions
        /// (<see cref="ResetFeaturesAsync"/>), and the answers given about the whole project. Only KoboldLair's own folder for the project is cleared, never an imported project's
        /// repository (TASK-342).
        /// </summary>
        /// <param name="projectIdOrName">Project ID or name</param>
        /// <param name="keepHistory">If true, preserves dragon-history.json for conversation context</param>
        /// <returns>Success message or error</returns>
        public async Task<(bool Success, string Message)> ResetProjectAsync(string projectIdOrName, bool keepHistory = false)
        {
            var project = _repository.GetById(projectIdOrName) ?? _repository.GetByName(projectIdOrName);
            if (project == null)
                return (false, $"Project '{projectIdOrName}' not found.");

            // Cannot reset a cancelled project
            if (project.ExecutionState == ProjectExecutionState.Cancelled)
                return (false, $"Cannot reset cancelled project '{project.Name}'. Delete and recreate instead.");

            // 1. Resolve the folder first, so a refused reset changes nothing
            var importedFrom = ImportedSource(project);
            var projectFolder = importedFrom == null
                ? ResolveProjectFolder(project)
                : string.IsNullOrEmpty(project.Paths.Output) ? null : Path.GetFullPath(project.Paths.Output);
            if (string.IsNullOrEmpty(projectFolder) || !Directory.Exists(projectFolder))
                return (false, $"Project folder not found for '{project.Name}'.");
            if (importedFrom != null && IsSameOrInside(importedFrom, projectFolder))
                return (false, $"Cannot reset '{project.Name}': its repository '{importedFrom}' is in KoboldLair's own folder for " +
                    "the project, so a reset would delete the repository's files.");

            // The features live beside the specification
            var featuresFolder = !string.IsNullOrWhiteSpace(project.Paths.Specification)
                                 && Path.GetDirectoryName(Path.GetFullPath(project.Paths.Specification)) is { } specFolder
                                 && Directory.Exists(specFolder) ? specFolder : projectFolder;
            try
            {
                SpecificationService.EnsureReadable(featuresFolder);
            }
            catch (ProjectFileUnreadableException ex)
            {
                return (false, $"Cannot reset '{project.Name}', nothing was changed: {ex.Message}");
            }

            _logger.LogInformation("🔄 Resetting project '{ProjectName}' to initial state...", project.Name);

            // 2-3. Stop all active Drakes (which stops their Kobolds) and clear the Wyvern assignment
            var (removedCount, _) = ReleaseAgents(project);
            if (removedCount > 0)
                _logger.LogInformation("🛑 Stopped {Count} Drake(s) for project '{ProjectName}'", removedCount, project.Name);
            project.Tracking.WyvernId = null;

            var features = await ResetFeaturesAsync(project, featuresFolder);
            var (removedTasks, _) = await DeleteTaskAndPlanRowsAsync(project.Id);
            if (Decisions != null)
                await Decisions.DeleteForProjectAsync(project.Id, ofTasksOnly: true);

            // 4. Delete generated files (tasks, analysis, plans, workspace, wyrm)
            var deletedItems = new List<string>();
            var cleared = await ClearConversationAsync(project, deleted: false, keepHistory);
            void TryDelete(string path, string label)
            {
                try
                {
                    if (File.Exists(path)) { File.Delete(path); deletedItems.Add(label); }
                    else if (Directory.Exists(path)) { Directory.Delete(path, true); deletedItems.Add(label); }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to delete {Label} at {Path}", label, path);
                }
            }

            TryDelete(Path.Combine(projectFolder, "wyrm-recommendation.json"), "wyrm-recommendation");
            TryDelete(Path.Combine(projectFolder, "analysis.md"), "analysis.md");
            TryDelete(Path.Combine(projectFolder, "analysis.json"), "analysis.json");
            TryDelete(Path.Combine(projectFolder, "tasks"), "tasks/");
            TryDelete(Path.Combine(projectFolder, "kobold-plans"), "kobold-plans/");
            TryDelete(Path.Combine(projectFolder, "planning-context.json"), "planning-context");
            TryDelete(Path.Combine(projectFolder, "notifications.json"), "notifications");
            // Keep specification.md and specification.features.json: the person wrote them (TASK-375)
            // Keep project-conventions.json and conventions.md: Wyrm's lasting records, updated by the next analysis (TASK-215)

            // Optionally clear workspace
            var workspacePath = Path.Combine(projectFolder, "workspace");
            TryDelete(workspacePath, "workspace/");

            // Optionally clear git worktrees
            var worktreesPath = Path.Combine(projectFolder, ".worktrees");
            if (Directory.Exists(worktreesPath))
            {
                try
                {
                    await _gitService.TryPruneWorktreesAsync(projectFolder, _logger);
                    TryDelete(worktreesPath, ".worktrees/");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to clean up worktrees for '{ProjectName}'", project.Name);
                }
            }

            if (!keepHistory)
                TryDelete(Path.Combine(projectFolder, "dragon-history.json"), "dragon-history");

            // 5. Reset project model — spec is preserved, so go back to New (ready for Wyrm)
            project.Status = ProjectStatus.New;
            project.ExecutionState = ProjectExecutionState.Running;
            project.Paths.Analysis = null;
            project.Paths.TaskFiles.Clear();
            project.Tracking.ErrorMessage = null;
            project.Tracking.PendingAreas.Clear();
            project.Tracking.LastProcessedContentHash = null;
            project.Tracking.WyvernId = null;
            project.Timestamps.AnalyzedAt = null;
            project.Timestamps.LastProcessedAt = null;
            project.Timestamps.UpdatedAt = DateTime.UtcNow;
            project.VerificationStatus = VerificationStatus.NotStarted;
            project.VerificationStartedAt = null;
            project.VerificationCompletedAt = null;
            project.VerificationReport = null;
            project.VerificationChecks.Clear();

            _repository.Update(project);

            if (removedTasks > 0)
                deletedItems.Add($"{removedTasks} task(s) in the database");
            var summary = deletedItems.Count > 0
                ? $"Cleared: {string.Join(", ", deletedItems)}"
                : "No files to clear";

            _logger.LogInformation("✅ Project '{ProjectName}' reset to New state. {Summary}", project.Name, summary);

            var repositoryNote = importedFrom == null ? "" : $"\n\nIts repository '{importedFrom}' was not touched.";
            if (!cleared)
                repositoryNote += "\n\nIts Dragon conversation could not be removed; the server log says why.";
            return (true, $"Project '{project.Name}' has been reset. {summary}.{repositoryNote}\n\nSpecification preserved{(features > 0 ? $", with its {features} feature(s) and their decisions" : "")}. Commits and branches in git stay. Wyrm will pick it up for re-analysis on the next cycle.");
        }

        /// <summary>The source folder an imported project was registered from, whether or not it still exists; null for one KoboldLair created.</summary>
        private static string? ImportedSource(Project project) =>
            project.Metadata.TryGetValue("IsExistingProject", out var imported) && imported == "true"
            && project.Metadata.TryGetValue("SourcePath", out var source) && !string.IsNullOrWhiteSpace(source)
                ? Path.GetFullPath(source)
                : null;

        private static bool IsSameOrInside(string path, string folder)
        {
            static string Normal(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) + Path.DirectorySeparatorChar;
            return Normal(path).StartsWith(Normal(folder), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The project's git root: an imported project's <c>SourcePath</c>, else its KoboldLair folder (where its
        /// specification lives); null when neither exists.
        /// </summary>
        public string? ResolveProjectFolder(Project project)
        {
            // External projects use SourcePath
            if (project.Metadata.TryGetValue("IsExistingProject", out var isExisting) &&
                isExisting == "true" &&
                project.Metadata.TryGetValue("SourcePath", out var sourcePath) &&
                Directory.Exists(sourcePath))
            {
                return sourcePath;
            }

            // Standard projects: resolve from specification path
            var specPath = project.Paths.Specification;
            if (!string.IsNullOrEmpty(specPath))
            {
                var fullPath = Path.IsPathRooted(specPath) ? specPath : Path.Combine(_projectsPath, specPath);
                var dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    return dir;
            }

            // Fallback: projects path + sanitized name
            var sanitized = string.Join("_", project.Name.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries))
                .Trim().Replace(" ", "-").ToLowerInvariant();
            var fallback = Path.Combine(_projectsPath, sanitized);
            return Directory.Exists(fallback) ? fallback : null;
        }

        /// <summary>
        /// Marks a project's specification as modified, triggering reprocessing by Wyvern.
        /// Called when Dragon updates an existing specification. Returns when the change is analysed, or why it is not, in a
        /// sentence for the person (TASK-385).
        /// </summary>
        public string MarkSpecificationModified(string specificationPath)
        {
            var project = string.IsNullOrEmpty(specificationPath) ? null : _repository.GetBySpecificationPath(specificationPath);
            if (project == null)
            {
                _logger.LogDebug("No project found for specification: {Path}", specificationPath);
                return "No project is registered for it yet: it is analysed once it is registered and approved.";
            }

            lock (_statusGate)
            {
                var analysing = _analysing.TryUpdate(project.Id, true, false) || _analysing.ContainsKey(project.Id);
                MoveToModified(project);
                return WhenAnalysed(project, analysing);
            }
        }

        private string WhenAnalysed(Project project, bool analysing) => project switch
        {
            { Status: ProjectStatus.Prototype } =>
                "The specification is not approved yet: nothing is analysed until the person approves it.",
            { ExecutionState: ProjectExecutionState.Cancelled } => "The project is cancelled, so it is not analysed.",
            { Status: ProjectStatus.Failed } =>
                "The project has failed, so the change is not analysed until its analysis is retried (Warden's `retry_analysis`).",
            { ExecutionState: not ProjectExecutionState.Running } => $"The project is {project.ExecutionState}: it is analysed once it is resumed.",
            _ when !IsAgentEnabled(project.Id, "wyvern") => "Wyvern is switched off for this project, so it is not analysed until Wyvern is switched on.",
            _ when analysing => "An analysis is running now; the change is analysed right after it.",
            { Status: ProjectStatus.New or ProjectStatus.WyrmAssigned } => "The project's coming analysis takes the change in.",
            _ => "Wyvern takes it up within about 60 seconds."
        };

        private void MoveToModified(Project project)
        {
            // Only mark as modified if already analyzed. Awaiting verification and verified too (TASK-385): the change was
            // saved, the project completed, and what it asked for was never planned
            if (project.Status is ProjectStatus.Analyzed or ProjectStatus.InProgress or ProjectStatus.AwaitingVerification
                or ProjectStatus.Verified or ProjectStatus.Completed)
            {
                if (project.Status == ProjectStatus.AwaitingVerification)
                {
                    // A verification going on is of the work before the change; its end decides nothing
                    project.VerificationStatus = VerificationStatus.NotStarted;
                    project.VerificationStartedAt = null;
                }

                // Stop active Drakes before transitioning to prevent Kobolds from continuing
                // on stale specification while reanalysis runs
                if (project.Status == ProjectStatus.InProgress && _drakeFactory != null)
                {
                    var removedCount = _drakeFactory.RemoveAllDrakesForProject(project.Id);
                    if (removedCount > 0)
                    {
                        _logger.LogInformation("🛑 Stopped {Count} Drake(s) for project '{ProjectName}' before spec reprocessing",
                            removedCount, project.Name);
                    }
                }

                project.Status = ProjectStatus.SpecificationModified;
                project.Timestamps.UpdatedAt = DateTime.UtcNow;
                _repository.Update(project);
                _logger.LogInformation("📝 Specification modified for project: {ProjectName} - will be reprocessed", project.Name);
            }
        }

        /// <summary>
        /// Gets a project by its specification path
        /// </summary>
        public Project? GetProjectBySpecificationPath(string specificationPath)
        {
            return _repository.GetBySpecificationPath(specificationPath);
        }

        /// <summary>
        /// Gets all projects
        /// </summary>
        public List<Project> GetAllProjects()
        {
            return _repository.GetAll();
        }

        /// <summary>
        /// Once modes are enforced (TASK-246), a project in workspace mode would lose the external paths it was granted while
        /// the mode did nothing: such a project moves to relaxed, so it keeps what it had. Runs at startup; returns how many
        /// moved.
        /// </summary>
        public async Task<int> RelaxProjectsWithGrantedPathsAsync()
        {
            var moved = 0;
            foreach (var project in _repository.GetAll())
            {
                if (!Models.Configuration.SandboxModes.RelaxForGrantedPaths(project.Security))
                    continue;
                await _repository.UpdateAsync(project);
                moved++;
                _logger.LogInformation("Project {Name} had granted paths in workspace mode; its sandbox mode is now relaxed", project.Name);
            }
            return moved;
        }

        /// <summary>
        /// Gets projects by status
        /// </summary>
        public List<Project> GetProjectsByStatus(ProjectStatus status)
        {
            return _repository.GetByStatus(status);
        }

        /// <summary>
        /// Gets a project by ID
        /// </summary>
        public Project? GetProject(string projectId)
        {
            return _repository.GetById(projectId);
        }

        /// <summary>
        /// Gets statistics about projects
        /// </summary>
        public ProjectStatistics GetStatistics()
        {
            var allProjects = _repository.GetAll();
            return new ProjectStatistics
            {
                TotalProjects = allProjects.Count,
                PrototypeProjects = allProjects.Count(p => p.Status == ProjectStatus.Prototype),
                NewProjects = allProjects.Count(p => p.Status == ProjectStatus.New),
                WyvernAssignedProjects = allProjects.Count(p => p.Status == ProjectStatus.WyrmAssigned),
                AnalyzedProjects = allProjects.Count(p => p.Status == ProjectStatus.Analyzed),
                SpecificationModifiedProjects = allProjects.Count(p => p.Status == ProjectStatus.SpecificationModified),
                InProgressProjects = allProjects.Count(p => p.Status == ProjectStatus.InProgress),
                CompletedProjects = allProjects.Count(p => p.Status == ProjectStatus.Completed),
                FailedProjects = allProjects.Count(p => p.Status == ProjectStatus.Failed)
            };
        }

        /// <summary>
        /// Registers an existing project from a source directory on disk.
        /// Creates a project entry pointing to the existing codebase, ready for specification creation.
        /// </summary>
        /// <param name="projectName">Name for the project</param>
        /// <param name="sourcePath">Path to the existing project source code</param>
        /// <returns>Project ID if successful, null otherwise</returns>
        public string? RegisterExistingProject(string projectName, string sourcePath, string ownerId)
        {
            if (string.IsNullOrWhiteSpace(ownerId))
                throw new ArgumentException("A project owner (sub) is required to register a project (FEATURE-019 D8).", nameof(ownerId));

            // Normalize the path
            sourcePath = Path.GetFullPath(sourcePath);

            if (!Directory.Exists(sourcePath))
            {
                _logger.LogWarning("Cannot register project - source path does not exist: {Path}", sourcePath);
                return null;
            }

            // Check if project already exists with this source path
            var existing = _repository.GetAll()
                .FirstOrDefault(p => p.Metadata.TryGetValue("SourcePath", out var sp) &&
                    string.Equals(sp, sourcePath, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                _logger.LogWarning("Project already exists for source path: {Path} (ID: {Id})", sourcePath, existing.Id);
                return existing.Id;
            }

            // Also check by name
            var byName = _repository.GetByName(projectName);
            if (byName != null)
            {
                _logger.LogWarning("Project already exists with name: {Name} (ID: {Id})", projectName, byName.Id);
                return byName.Id;
            }

            // Create consolidated project folder under ./projects/
            var projectFolder = CreateProjectFolder(projectName);

            var project = new Project
            {
                Name = projectName,
                OwnerId = ownerId,
                Paths = new ProjectPaths
                {
                    Specification = "", // Will be set when Dragon creates the specification
                    Output = projectFolder
                },
                Status = ProjectStatus.Prototype,
                Metadata = new Dictionary<string, string>
                {
                    ["SourcePath"] = sourcePath,
                    ["IsExistingProject"] = "true",
                    ["ImportedAt"] = DateTime.UtcNow.ToString("O")
                }
            };

            EnablePipelineAgents(project);

            _repository.Add(project);

            // Auto-configure external paths from project references
            AutoConfigureExternalPaths(project, sourcePath);
            // As any grant does; until TASK-364 only the next server start did it
            SandboxModes.RelaxForGrantedPaths(project.Security);

            // Save the project again with the external paths that were added
            _repository.Update(project);

            _logger.LogInformation("✨ Registered existing project: {ProjectName} (ID: {ProjectId}) from {SourcePath}",
                projectName, project.Id, sourcePath);

            return project.Id;
        }

        /// <summary>
        /// Auto-discovers project references and configures external paths and metadata.
        /// Non-fatal if discovery fails.
        /// </summary>
        private void AutoConfigureExternalPaths(Project project, string sourcePath)
        {
            try
            {
                // Add the source path itself as an allowed external path
                var canonicalSourcePath = GetCanonicalPath(sourcePath);
                AddExternalPathToProject(project, canonicalSourcePath);

                // Discover project references
                var discovery = ProjectReferenceDiscoverer.DiscoverReferences(sourcePath);

                // Add each external directory as an allowed path
                foreach (var extDir in discovery.ExternalDirectories)
                {
                    var canonicalExtDir = GetCanonicalPath(extDir);
                    AddExternalPathToProject(project, canonicalExtDir);
                }

                // Store discovery metadata on the project
                if (discovery.PrimaryProjectFile != null)
                {
                    project.Metadata["ProjectFile"] = discovery.PrimaryProjectFile;
                }
                if (!string.IsNullOrEmpty(discovery.ProjectType))
                {
                    project.Metadata["ProjectType"] = discovery.ProjectType;
                }
                // Store external project references as structured data
                if (discovery.References.Any(r => r.IsExternal))
                {
                    project.ExternalProjectReferences = discovery.References
                        .Where(r => r.IsExternal)
                        .Select(r => new ExternalProjectReference
                        {
                            Name = r.Name,
                            Path = r.DirectoryPath,
                            RelativePath = Path.GetRelativePath(sourcePath, r.DirectoryPath).Replace('\\', '/')
                        })
                        .ToList();
                }

                _repository.Update(project);

                _logger.LogInformation(
                    "📦 Auto-configured {ExtCount} external path(s) for project {ProjectName} (type: {ProjectType})",
                    discovery.ExternalDirectories.Count, project.Name, discovery.ProjectType);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to auto-configure external paths for project {ProjectName}", project.Name);
            }
        }

        /// <summary>
        /// Adds an external path directly to the project's Security.AllowedExternalPaths list.
        /// </summary>
        private static void AddExternalPathToProject(Project project, string normalizedPath)
        {
            if (!project.Security.AllowedExternalPaths.Contains(normalizedPath, StringComparer.OrdinalIgnoreCase))
            {
                project.Security.AllowedExternalPaths.Add(normalizedPath);
            }
        }

        /// <summary>
        /// Updates the specification path for a project.
        /// Called after a specification file is created for an existing project.
        /// </summary>
        /// <param name="projectId">Project ID or name</param>
        /// <param name="specificationPath">Path to the specification file</param>
        /// <returns>True if updated successfully</returns>
        public bool UpdateSpecificationPath(string projectId, string specificationPath)
        {
            var project = _repository.GetById(projectId) ?? _repository.GetByName(projectId);
            if (project == null)
            {
                _logger.LogWarning("Cannot update specification path - project not found: {ProjectId}", projectId);
                return false;
            }

            project.Paths.Specification = specificationPath;
            project.Timestamps.UpdatedAt = DateTime.UtcNow;
            _repository.Update(project);

            _logger.LogInformation("Updated specification path for project '{ProjectName}': {Path}",
                project.Name, specificationPath);
            return true;
        }

        /// <summary>
        /// Approves a project specification, changing status from Prototype to New (async version).
        /// This allows Wyvern to start processing the project.
        /// Also creates an initial git commit if git is enabled.
        /// </summary>
        /// <param name="projectId">Project ID or name</param>
        /// <returns>True if approved successfully</returns>
        public async Task<bool> ApproveProjectAsync(string projectId, string approvedBy = "Dragon")
        {
            var project = _repository.GetById(projectId) ?? _repository.GetByName(projectId);
            if (project == null)
            {
                _logger.LogWarning("Cannot approve project - not found: {ProjectId}", projectId);
                return false;
            }

            if (project.Status != ProjectStatus.Prototype)
            {
                _logger.LogWarning("Cannot approve project {ProjectName} - status is {Status}, not Prototype",
                    project.Name, project.Status);
                return false;
            }

            // If specification path is empty, try to find it in the project folder
            if (string.IsNullOrEmpty(project.Paths.Specification))
            {
                var specPath = Path.Combine(project.Paths.Output, "specification.md");
                if (File.Exists(specPath))
                {
                    // Absolute, as every other writer stores it: readers resolve it against the working directory (TASK-385)
                    project.Paths.Specification = Path.GetFullPath(specPath);
                    _logger.LogInformation("Auto-detected specification path for project '{ProjectName}': {Path}",
                        project.Name, project.Paths.Specification);
                }
                else
                {
                    _logger.LogWarning("Cannot approve project '{ProjectName}' - specification file not found at {Path}",
                        project.Name, specPath);
                    return false;
                }
            }

            project.Status = ProjectStatus.New;
            project.Timestamps.UpdatedAt = DateTime.UtcNow;
            _repository.Update(project);

            // Create initial git commit with the specification
            await CreateInitialGitCommitAsync(project);
            await RecordApprovalAsync(project, approvedBy);

            _logger.LogInformation("✅ Project '{ProjectName}' approved and ready for Wyvern processing", project.Name);
            return true;
        }

        /// <summary>Where a specification's history is recorded (TASK-233); set at startup. Null: no history.</summary>
        public Services.EventSourcing.SpecificationEventService? SpecificationEvents { get; set; }

        /// <summary>
        /// Records the approval in the specification's history, under its stable id (TASK-233, TASK-226). A failure is
        /// logged; the approval stands.
        /// </summary>
        private async Task RecordApprovalAsync(Project project, string approvedBy)
        {
            if (SpecificationEvents == null || string.IsNullOrEmpty(project.Paths.Specification))
                return;
            try
            {
                var path = project.Paths.Specification;
                var full = Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(_projectsPath, path));
                if (!File.Exists(full))
                    full = Path.GetFullPath(path);
                var folder = Path.GetDirectoryName(full)!;
                var spec = new Specification
                {
                    Name = project.Name, FilePath = full, ProjectFolder = folder, ProjectId = project.Id,
                    Content = File.Exists(full) ? await File.ReadAllTextAsync(full) : ""
                };
                await SpecificationService.LoadFeaturesAsync(spec, folder);
                var id = await SpecificationService.EnsureIdAsync(spec, SpecificationEvents);
                await SpecificationEvents.RecordSpecificationApprovedAsync(id, approvedBy);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not record the approval of project {Name} in its specification's history", project.Name);
            }
        }

        /// <summary>
        /// Approves a project specification, changing status from Prototype to New.
        /// This allows Wyvern to start processing the project.
        /// Also creates an initial git commit if git is enabled.
        /// Note: Prefer ApproveProjectAsync() for non-blocking operation.
        /// </summary>
        /// <param name="projectId">Project ID or name</param>
        /// <returns>True if approved successfully</returns>
        public bool ApproveProject(string projectId, string approvedBy = "Dragon")
        {
            return ApproveProjectAsync(projectId, approvedBy).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Creates an initial git commit when a project is approved
        /// </summary>
        private async Task CreateInitialGitCommitAsync(Project project)
        {
            if (string.IsNullOrEmpty(project.Paths.Output))
                return;

            try
            {
                if (!await _gitService.IsGitInstalledAsync())
                    return;

                if (!await _gitService.IsRepositoryAsync(project.Paths.Output))
                    return;

                // Stage all files
                await _gitService.StageAllAsync(project.Paths.Output);

                // Create initial commit
                var commitResult = await _gitService.CommitChangesAsync(
                    project.Paths.Output,
                    $"Initial commit: {project.Name} specification\n\nProject approved and ready for development.",
                    "Dragon");

                if (commitResult == CommitResult.Committed)
                {
                    _logger.LogInformation("Created initial git commit for project: {ProjectName}", project.Name);
                }
                else if (commitResult == CommitResult.NoChanges)
                {
                    // Spec file may already be tracked from a prior approval — not an error here
                    _logger.LogDebug("Initial commit: nothing to commit for {ProjectName} (already up to date)", project.Name);
                }
                else
                {
                    _logger.LogWarning("Initial git commit failed for project {ProjectName}", project.Name);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to create initial git commit for project: {ProjectName}", project.Name);
            }
        }

        /// <summary>
        /// Sanitizes project name for use as directory name
        /// </summary>
        private string SanitizeProjectName(string projectName)
        {
            var invalidChars = Path.GetInvalidFileNameChars();
            var sanitized = string.Join("_", projectName.Split(invalidChars, StringSplitOptions.RemoveEmptyEntries));
            return sanitized.Trim().Replace(" ", "-").ToLowerInvariant();
        }

        /// <summary>
        /// Computes a hash of content for change detection
        /// </summary>
        private static string ComputeContentHash(string content)
        {
            using var sha256 = System.Security.Cryptography.SHA256.Create();
            var bytes = System.Text.Encoding.UTF8.GetBytes(content);
            var hash = sha256.ComputeHash(bytes);
            return Convert.ToBase64String(hash);
        }

        /// <summary>
        /// Sets provider configuration for a project
        /// </summary>
        public async Task SetProjectProvidersAsync(string projectId, string agentType, string? provider, string? model = null)
        {
            var project = _repository.GetById(projectId);
            if (project == null)
            {
                throw new InvalidOperationException($"Project not found: {projectId}");
            }

            await _repository.SetProjectProviderAsync(projectId, agentType, provider, model);
            _logger.LogInformation("Updated {AgentType} provider to {Provider} for project: {ProjectName}",
                agentType, provider, project.Name);
        }

        /// <summary>
        /// Gets provider configuration for a project (returns the project itself with agent configs)
        /// </summary>
        public Project? GetProjectConfig(string projectId)
        {
            return _repository.GetById(projectId);
        }

        /// <summary>
        /// Toggles whether an agent type is enabled for a project
        /// </summary>
        public async Task SetAgentEnabledAsync(string projectId, string agentType, bool enabled)
        {
            var project = _repository.GetById(projectId);
            if (project == null)
            {
                throw new InvalidOperationException($"Project not found: {projectId}");
            }

            await _repository.SetAgentEnabledAsync(projectId, agentType, enabled);
            _logger.LogInformation("{AgentType} {Status} for project: {ProjectName}",
                agentType, enabled ? "enabled" : "disabled", project.Name);
        }

        /// <summary>
        /// Checks if an agent type is enabled for a project
        /// </summary>
        public bool IsAgentEnabled(string projectId, string agentType)
        {
            var project = _repository.GetById(projectId);
            if (project == null)
            {
                throw new InvalidOperationException($"Project not found: {projectId}");
            }

            return _repository.IsAgentEnabled(projectId, agentType);
        }

        /// <summary>
        /// Sets the maximum parallel kobolds limit for a project
        /// </summary>
        public async Task SetMaxParallelKoboldsAsync(string projectId, int maxParallel)
        {
            var project = _repository.GetById(projectId);
            if (project == null)
            {
                throw new InvalidOperationException($"Project not found: {projectId}");
            }

            if (maxParallel < 1)
            {
                throw new ArgumentException("MaxParallelKobolds must be at least 1");
            }

            await _repository.SetAgentLimitAsync(projectId, "kobold", maxParallel);
            _logger.LogInformation("Updated MaxParallelKobolds to {Max} for project: {ProjectName}",
                maxParallel, project.Name);
        }

        /// <summary>
        /// Gets the maximum parallel kobolds limit for a project
        /// </summary>
        public int GetMaxParallelKobolds(string projectId)
        {
            var project = _repository.GetById(projectId);
            if (project == null)
            {
                throw new InvalidOperationException($"Project not found: {projectId}");
            }

            return _repository.GetMaxParallel(projectId, "kobold", defaultValue: 1);
        }
    }

    /// <summary>A project being deleted, or reset with or without its conversation (<see cref="ProjectService.Cleared"/>).</summary>
    public sealed record ProjectCleared(Project Project, bool Deleted, bool KeepHistory);

    /// <summary>How <see cref="ProjectService.DeleteProjectAsync"/> ended.</summary>
    public enum ProjectDeletionOutcome { Deleted, NotFound, NotCancelled }

    /// <summary>
    /// Outcome of <see cref="ProjectService.DeleteProjectAsync"/>: whether the project was deleted, and what was removed or
    /// left, or why it was refused
    /// </summary>
    public sealed record ProjectDeletionResult(ProjectDeletionOutcome Outcome, string Message)
    {
        public bool Deleted => Outcome == ProjectDeletionOutcome.Deleted;
    }
}
