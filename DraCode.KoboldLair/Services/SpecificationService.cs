using System.Collections.Concurrent;
using System.Text.Json;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// Canonical persistence for project specifications and their features (TASK-043).
    /// <para>
    /// Owns the on-disk layout — <c>{projectFolder}/specification.md</c> for the markdown body and
    /// <c>{projectFolder}/specification.features.json</c> for the features (wrapped format carrying
    /// <c>specificationVersion</c> + <c>specificationContentHash</c>). Before this service the same
    /// read/write logic was copy-pasted across the Dragon council tools
    /// (<c>SpecificationManagementTool</c>, <c>FeatureManagementTool</c>, <c>DeleteFeatureTool</c>,
    /// <c>ProcessFeaturesTool</c>) — three identical private <c>SaveFeaturesAsync</c> bodies and a
    /// static <c>LoadFeaturesAsync</c> — which drifted from the (future) REST surface. Both the tools
    /// and the <c>/api/v1</c> resource endpoints now route through here, so they cannot diverge.
    /// </para>
    /// <para>
    /// The <b>persistence primitives are static</b> (they operate purely on a folder + a
    /// <see cref="Specification"/>, no instance state). The <b>instance</b> surface adds
    /// projects-path-relative, name-based load/create/update used by the stateless REST handlers
    /// (which, unlike the Dragon session, hold no in-memory specification cache).
    /// </para>
    /// </summary>
    public class SpecificationService
    {
        /// <summary>File name of the markdown specification body within a project folder.</summary>
        public const string SpecFileName = "specification.md";

        /// <summary>File name of the features sidecar (wrapped JSON) within a project folder.</summary>
        public const string FeaturesFileName = "specification.features.json";

        private readonly string _projectsPath;

        /// <summary>
        /// One gate per project folder (TASK-075), shared by every instance: a load-modify-save through this service runs
        /// alone on its project, so two REST edits never save over each other. Single server.
        /// </summary>
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

        private SemaphoreSlim GateFor(string name) => GateForFolder(ResolveProjectFolder(name));

        private static SemaphoreSlim GateForFolder(string folder) =>
            Gates.GetOrAdd(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                _ => new SemaphoreSlim(1, 1));

        /// <summary>
        /// Runs <paramref name="change"/> on a copy of a specification held since it was loaded (a Dragon session's,
        /// Wyvern's), alone on its project and after reading the files again (<see cref="RefreshAsync"/>), so it changes and
        /// saves what is on disk now, not what was there at load (TASK-244). <paramref name="change"/> saves through the
        /// static primitives (<see cref="PersistFeaturesAsync"/>) and must not call a gated method for the same project.
        /// </summary>
        public static async Task<T> EditAsync<T>(Specification spec, Func<Task<T>> change)
        {
            var folder = ResolveFolder(spec);
            if (string.IsNullOrEmpty(folder))
                return await change();
            var gate = GateForFolder(folder);
            await gate.WaitAsync();
            try
            {
                await RefreshAsync(spec, folder);
                return await change();
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>Runs <paramref name="work"/> alone on the project in <paramref name="folder"/>, reading nothing first.</summary>
        public static async Task<T> UnderGateAsync<T>(string folder, Func<Task<T>> work)
        {
            var gate = GateForFolder(folder);
            await gate.WaitAsync();
            try
            {
                return await work();
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// Reads a held specification's text and features (with the version and hash the sidecar keeps) from disk again.
        /// What is missing on disk is left as it is.
        /// </summary>
        public static async Task RefreshAsync(Specification spec, string folder)
        {
            if (!string.IsNullOrEmpty(spec.FilePath) && File.Exists(spec.FilePath))
                spec.Content = await File.ReadAllTextAsync(spec.FilePath);
            await LoadFeaturesAsync(spec, folder);
        }

        /// <summary>
        /// Loads the specification and runs <paramref name="work"/> on it (null when there is none) while no other edit of
        /// the project through this service runs: the way to change features or anything else loaded from disk and saved
        /// back (TASK-075). <paramref name="work"/> saves what it changed (<see cref="PersistFeaturesAsync"/>); it must not
        /// call another gated method of this service for the same project.
        /// </summary>
        public async Task<T> WithSpecificationAsync<T>(string name, Func<Specification?, Task<T>> work)
        {
            var gate = GateFor(name);
            await gate.WaitAsync();
            try
            {
                return await work(await LoadByNameAsync(name));
            }
            finally
            {
                gate.Release();
            }
        }

        public SpecificationService(string? projectsPath = "./projects")
        {
            _projectsPath = projectsPath ?? "./projects";
        }

        /// <summary>
        /// Where changes are recorded as history (TASK-226): a save through this service (REST, a definition) records
        /// one, and a loaded specification's id is settled against it. Null: no history.
        /// </summary>
        public EventSourcing.SpecificationEventService? EventService { get; set; }

        /// <summary>
        /// Settles <paramref name="spec"/>'s id (TASK-226): the saved one when it has one; else, on its first load, the
        /// history recorded under the old per-load ids is gathered under a new id (<see
        /// cref="EventSourcing.SpecificationEventService.GatherHistoryAsync"/>), which is saved in the sidecar and mirrored
        /// to the project (<see cref="EventSourcing.SpecificationEventService.IdAssigned"/>). Returns the id.
        /// </summary>
        public static async Task<string> EnsureIdAsync(Specification spec, EventSourcing.SpecificationEventService? events)
        {
            if (spec.IdStored)
                return spec.Id;
            var folder = ResolveFolder(spec);
            if (!string.IsNullOrEmpty(folder) && ReadStoredId(folder) is { } saved)
            {
                spec.Id = saved; // another reader settled it meanwhile
                spec.IdStored = true;
                return spec.Id;
            }

            var id = events != null ? await events.GatherHistoryAsync(spec) : Guid.NewGuid();
            spec.Id = id.ToString();
            spec.IdStored = true;
            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                await PersistFeaturesAsync(spec);
            if (events?.IdAssigned is { } assigned)
            {
                try { await assigned(spec); } catch { /* the mirror is a copy; the sidecar holds the id */ }
            }
            return spec.Id;
        }

        /// <summary>
        /// The specification id saved in the sidecar in <paramref name="folderPath"/>, or null when there is none (TASK-226).
        /// Throws <see cref="ProjectFileUnreadableException"/> when the sidecar does not parse (TASK-343).
        /// </summary>
        public static string? ReadStoredId(string? folderPath)
        {
            var probe = new Specification();
            if (!string.IsNullOrEmpty(folderPath) && ReadText(Path.Combine(folderPath, FeaturesFileName)) is { } json)
                Parse(probe, Path.Combine(folderPath, FeaturesFileName), json);
            return probe.IdStored ? probe.Id : null;
        }

        /// <summary>
        /// Throws <see cref="ProjectFileUnreadableException"/> when the sidecar in <paramref name="folderPath"/> exists and
        /// does not parse: checked before a specification's text is written, so a refused save changes nothing (TASK-343).
        /// </summary>
        public static void EnsureReadable(string? folderPath) => ReadStoredId(folderPath);

        /// <summary>A file's text, null when there is none. Shares the file, so a save can replace it meanwhile.</summary>
        private static string? ReadText(string path)
        {
            try
            {
                using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
        }

        // ---- Path helpers ---------------------------------------------------

        /// <summary>
        /// Sanitizes a project/specification name into a folder name (lowercase, spaces → dashes,
        /// invalid path chars stripped). Mirrors the prior tool logic so existing folders resolve.
        /// </summary>
        public static string SanitizeProjectName(string projectName)
        {
            var invalidChars = Path.GetInvalidFileNameChars();
            var sanitized = string.Join("_", projectName.Split(invalidChars, StringSplitOptions.RemoveEmptyEntries));
            return sanitized.Trim().Replace(" ", "-").ToLowerInvariant();
        }

        /// <summary>
        /// Why a new project cannot have <paramref name="name"/>, or null when it can (TASK-363): its folder must be one of
        /// its own directly under the projects path. A name of dots, or with nothing left once sanitized, is the projects path
        /// or its parent; one starting with a dot is KoboldLair's own (<c>.home</c>); Windows drops a dot at the end, so
        /// <c>shop.</c> would be <c>shop</c>'s folder; and a backslash is a separator here on every system.
        /// </summary>
        public static string? NameProblem(string? name)
        {
            var folder = SanitizeProjectName(name ?? "");
            return folder.Length == 0 || folder[0] == '.' || folder[^1] == '.' || folder.Contains('\\')
                ? $"'{name}' cannot be a project's name: use letters or digits, and no dot at the start or the end."
                : null;
        }

        /// <summary>Resolves the consolidated project folder for a spec name: <c>{projectsPath}/{sanitized}</c>.</summary>
        public string ResolveProjectFolder(string name) =>
            Path.Combine(_projectsPath, SanitizeProjectName(name));

        // ---- Static persistence primitives (shared with the Dragon tools) ---

        /// <summary>
        /// Writes the features sidecar for <paramref name="spec"/> in wrapped format
        /// (<c>specificationVersion</c> + <c>specificationContentHash</c> + <c>features</c>). Resolves the
        /// folder from <see cref="Specification.ProjectFolder"/>, falling back to the spec file's directory.
        /// No-ops when no folder can be determined. Throws on I/O failure (callers decide how to surface it), and never
        /// saves over a sidecar that does not parse (<see cref="ProjectFileUnreadableException"/>, TASK-343).
        /// </summary>
        public static async Task PersistFeaturesAsync(Specification spec)
        {
            var folder = ResolveFolder(spec);
            if (string.IsNullOrEmpty(folder))
                return;

            var featuresPath = Path.Combine(folder, FeaturesFileName);
            var storedId = ReadStoredId(folder);
            var featuresData = new Dictionary<string, object?>
            {
                ["specificationVersion"] = spec.Version,
                ["specificationContentHash"] = spec.ContentHash,
                ["features"] = spec.Features
            };
            if (spec.LifecycleLayer is { } lifecycle)
                featuresData["lifecycleLayer"] = lifecycle; // TASK-211
            // The specification's stable id (TASK-226): its own once settled, else the one already saved is kept
            if ((spec.IdStored ? spec.Id : storedId) is { } id)
                featuresData["specificationId"] = id;
            var json = JsonSerializer.Serialize(featuresData, new JsonSerializerOptions { WriteIndented = true });
            await AtomicText.WriteAsync(featuresPath, json);
        }

        /// <summary>
        /// Loads features from the sidecar into <paramref name="spec"/>. Handles both the wrapped format
        /// (object with <c>features</c> + version/hash) and the legacy bare-array format. No-ops when the file is
        /// absent; one that does not parse throws <see cref="ProjectFileUnreadableException"/> and leaves
        /// <paramref name="spec"/> as it was (TASK-343).
        /// </summary>
        public static Task LoadFeaturesAsync(Specification spec, string folderPath)
        {
            if (!string.IsNullOrEmpty(folderPath) && ReadText(Path.Combine(folderPath, FeaturesFileName)) is { } json)
                Parse(spec, Path.Combine(folderPath, FeaturesFileName), json);
            return Task.CompletedTask;
        }

        private static void Parse(Specification spec, string featuresPath, string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);

                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("features", out var featuresProp))
                {
                    // Everything is read before anything is set, so a bad file leaves the specification as it was
                    var features = JsonSerializer.Deserialize<List<Feature>>(featuresProp.GetRawText());
                    int? version = doc.RootElement.TryGetProperty("specificationVersion", out var versionProp) ? versionProp.GetInt32() : null;
                    var hash = doc.RootElement.TryGetProperty("specificationContentHash", out var hashProp)
                        ? hashProp.GetString() ?? string.Empty : null;
                    if (features != null)
                        spec.Features = features;
                    if (version != null)
                        spec.Version = version.Value;
                    if (hash != null)
                        spec.ContentHash = hash;
                    if (doc.RootElement.TryGetProperty("specificationId", out var idProp) &&
                        idProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idProp.GetString()))
                    {
                        spec.Id = idProp.GetString()!; // TASK-226
                        spec.IdStored = true;
                    }
                    if (doc.RootElement.TryGetProperty("lifecycleLayer", out var lifecycleProp) &&
                        lifecycleProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        spec.LifecycleLayer = lifecycleProp.GetBoolean();
                }
                else
                {
                    // Legacy bare-array format
                    spec.Features = JsonSerializer.Deserialize<List<Feature>>(json) ?? throw new JsonException("null");
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                throw new ProjectFileUnreadableException(featuresPath, ex);
            }
        }

        /// <summary>
        /// The person's answer, given to Dragon when the specification in <paramref name="folderPath"/> was created, to
        /// whether its project uses the lifecycle layer (TASK-211); null when it was not asked.
        /// </summary>
        public static async Task<bool?> ReadLifecycleChoiceAsync(string folderPath)
        {
            var spec = new Specification();
            await LoadFeaturesAsync(spec, folderPath);
            return spec.LifecycleLayer;
        }

        // ---- Features (TASK-386): one way to add and remove one, for Dragon's tools and REST ----

        private static readonly Validation.FeatureValidator FeatureRules = new();

        /// <summary>What is wrong with a feature's name or description, or null.</summary>
        public static string? FeatureProblem(Feature feature)
        {
            var result = FeatureRules.Validate(feature);
            return result.IsValid ? null : string.Join("; ", result.Errors.Select(e => e.Message));
        }

        /// <summary>
        /// Adds a Draft feature, saves it and records it in the specification's history. Returns why it cannot be added, or
        /// null. Call it holding the project's gate (<see cref="EditAsync"/>, <see cref="WithSpecificationAsync"/>).
        /// </summary>
        public static async Task<string?> AddFeatureAsync(Specification spec, Feature feature, EventSourcing.SpecificationEventService? events)
        {
            if (FeatureProblem(feature) is { } problem)
                return problem;
            feature.SpecificationId = spec.Id;
            feature.Status = FeatureStatus.Draft;
            spec.WithFeatures(features =>
            {
                features.Add(feature);
                spec.UpdatedAt = DateTime.UtcNow;
            });
            await PersistFeaturesAsync(spec);
            await RecordAsync(spec, events, id => events!.RecordFeatureAddedAsync(id, feature));
            return null;
        }

        /// <summary>Marks a Draft feature Ready, so it is planned and built (TASK-381). False, changing nothing, for any other.</summary>
        public static bool TryMarkReady(Feature feature)
        {
            if (feature.Status != FeatureStatus.Draft)
                return false;
            feature.Status = FeatureStatus.Ready;
            feature.UpdatedAt = DateTime.UtcNow;
            return true;
        }

        /// <summary>
        /// Removes the feature <paramref name="which"/> names, saves and records it. Only a Draft one: a later one is planned
        /// or built. Returns the feature found (null: none) and whether it was removed. Call it holding the project's gate.
        /// </summary>
        public static async Task<(Feature? Feature, bool Removed)> RemoveFeatureAsync(Specification spec, Func<Feature, bool> which,
            string reason, EventSourcing.SpecificationEventService? events)
        {
            Feature? found = null;
            var removed = false;
            spec.WithFeatures(features =>
            {
                found = features.FirstOrDefault(which);
                if (found is not { Status: FeatureStatus.Draft })
                    return;
                removed = features.Remove(found);
                spec.UpdatedAt = DateTime.UtcNow;
            });
            if (!removed)
                return (found, false);
            await PersistFeaturesAsync(spec);
            await RecordAsync(spec, events, id => events!.RecordFeatureRemovedAsync(id, found!.Id, found.Name, reason));
            return (found, true);
        }

        private static async Task RecordAsync(Specification spec, EventSourcing.SpecificationEventService? events, Func<string, Task> record)
        {
            if (events == null)
                return;
            try { await record(await EnsureIdAsync(spec, events)); }
            catch { /* the history is not worth failing the change for */ }
        }

        /// <summary>How many features the project in <paramref name="folder"/> has, and how many are Draft.</summary>
        public static async Task<(int All, int Draft)> CountFeaturesAsync(string? folder)
        {
            var spec = new Specification();
            await LoadFeaturesAsync(spec, folder ?? "");
            return (spec.Features.Count, spec.Features.Count(f => f.Status == FeatureStatus.Draft));
        }

        /// <summary>A feature priority's place in a list, the most important first; an unknown word counts as medium.</summary>
        public static int PriorityRank(string? priority) => priority?.Trim().ToLowerInvariant() switch
        {
            "critical" => 0,
            "high" => 1,
            "low" => 3,
            _ => 2
        };

        private static string? ResolveFolder(Specification spec)
        {
            var folder = spec.ProjectFolder;
            if (string.IsNullOrEmpty(folder) && !string.IsNullOrEmpty(spec.FilePath))
                folder = Path.GetDirectoryName(spec.FilePath);
            return folder;
        }

        // ---- Instance, name-based surface (for the stateless REST handlers) -

        /// <summary>
        /// Loads a full specification (markdown body + features) by name from the consolidated layout,
        /// or <c>null</c> when no <c>specification.md</c> exists for that name.
        /// </summary>
        public async Task<Specification?> LoadByNameAsync(string name)
        {
            var folder = ResolveProjectFolder(name);
            var specPath = Path.Combine(folder, SpecFileName);
            if (!File.Exists(specPath))
                return null;

            var content = await File.ReadAllTextAsync(specPath);
            var spec = new Specification
            {
                Name = name,
                FilePath = specPath,
                ProjectFolder = folder,
                Content = content
            };
            await LoadFeaturesAsync(spec, folder);
            await EnsureIdAsync(spec, EventService);
            return spec;
        }

        /// <summary>
        /// Writes the markdown body for a spec (creating the project folder if needed) and returns the
        /// resulting <see cref="Specification"/>. Used by <c>PUT /projects/{id}/specification</c>; when the
        /// spec already exists its version is bumped and the features sidecar re-persisted with the new hash.
        /// </summary>
        public async Task<Specification> SaveContentAsync(string name, string content)
        {
            var gate = GateFor(name);
            await gate.WaitAsync();
            try
            {
                return await SaveContentCoreAsync(name, content);
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task<Specification> SaveContentCoreAsync(string name, string content)
        {
            var folder = ResolveProjectFolder(name);
            Directory.CreateDirectory(folder);
            var specPath = Path.Combine(folder, SpecFileName);

            EnsureReadable(folder); // before the text is written (TASK-343)
            var existing = await LoadByNameAsync(name);
            await File.WriteAllTextAsync(specPath, content);

            var spec = existing ?? new Specification
            {
                Name = name,
                FilePath = specPath,
                ProjectFolder = folder
            };
            var previousHash = existing?.ContentHash ?? "";
            spec.Content = content;
            if (existing != null)
            {
                // Updating: bump version + hash, then re-persist the sidecar so version/hash stay in sync.
                spec.IncrementVersion();
                await PersistFeaturesAsync(spec);
            }
            else
            {
                spec.ContentHash = Specification.ComputeHash(content);
                await EnsureIdAsync(spec, EventService);
            }

            // Recorded like a change Dragon makes (TASK-226); the history is not worth failing the save for
            if (EventService != null)
            {
                try
                {
                    if (existing != null)
                        await EventService.RecordSpecificationUpdatedAsync(spec.Id, content, previousHash, spec.Version);
                    else
                        await EventService.RecordSpecificationCreatedAsync(spec.Id, name, content, spec.ProjectId);
                }
                catch { /* non-critical, as for Dragon's tools */ }
            }
            return spec;
        }

        /// <summary>The heading definitions are kept under in the specification (TASK-207).</summary>
        public const string DefinitionsHeading = "## Definitions";

        /// <summary>
        /// Writes what the person defined into the specification (TASK-207, FEATURE-078 D20): one line, "- question — answer",
        /// at the end of the "## Definitions" section, which is added at the end when the specification has none. Saved
        /// through <see cref="SaveContentAsync"/>, so the version is bumped as for any change. Nothing happens for a project
        /// with no specification.
        /// </summary>
        public Task AppendDefinitionAsync(string name, string question, string answer) =>
            WithSpecificationAsync<bool>(name, async spec =>
            {
                if (spec == null)
                    return false;
                await SaveContentCoreAsync(name, WithDefinition(spec.Content, question, answer));
                return true;
            });

        private static string WithDefinition(string content, string question, string answer)
        {

            var line = $"- {OneLine(question)} — {OneLine(answer)}";
            var lines = content.Replace("\r\n", "\n").Split('\n').ToList();
            var heading = lines.FindIndex(l => l.Trim() == DefinitionsHeading);
            if (heading < 0)
            {
                while (lines.Count > 0 && lines[^1].Trim().Length == 0)
                    lines.RemoveAt(lines.Count - 1);
                lines.AddRange(new[] { "", DefinitionsHeading, "", line, "" });
            }
            else
            {
                // The section ends at the next heading of the same or a higher level, or at the end
                var end = lines.FindIndex(heading + 1, l => l.StartsWith("# ") || l.StartsWith("## "));
                var insertAt = end < 0 ? lines.Count : end;
                while (insertAt > heading + 1 && lines[insertAt - 1].Trim().Length == 0)
                    insertAt--;
                lines.Insert(insertAt, line);
                if (end >= 0 && lines[insertAt + 1].Trim().Length > 0)
                    lines.Insert(insertAt + 1, "");
            }
            return string.Join("\n", lines);
        }

        private static string OneLine(string text) => System.Text.RegularExpressions.Regex.Replace(text.Trim(), @"\s+", " ");
    }
}
