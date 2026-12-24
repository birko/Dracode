using System.Security.Cryptography;
using System.Text;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Models.Projects;

namespace DraCode.KoboldLair.Services
{
    /// <summary><c>KoboldLair:Previews</c> (TASK-143): where previews are written and the domain they are served under.</summary>
    public class PreviewOptions
    {
        /// <summary>The folder a separate static web server serves, one subfolder per preview. Unset: previews are off.</summary>
        public string? Path { get; set; }

        /// <summary>The preview domain (not KoboldLair's own); a preview is <c>https://&lt;name&gt;.&lt;Domain&gt;/</c>. Unset: off.</summary>
        public string? Domain { get; set; }

        /// <summary>The most a preview may hold. Default 100 MB.</summary>
        public long MaxBytes { get; set; } = 100L * 1024 * 1024;

        /// <summary>The most files a preview may hold. Default 5,000.</summary>
        public int MaxFiles { get; set; } = 5000;

        /// <summary>Days after a publish (or Keep) before the owner is reminded the preview is public. Default 30.</summary>
        public int ReminderDays { get; set; } = 30;
    }

    public enum PreviewOutcome { Published, Refused, NotConfigured, NotFound }

    /// <summary>What a publish did: its address, and what it left out (symlinks, dot-files).</summary>
    public sealed record PreviewPublishResult(PreviewOutcome Outcome, string Message, string? Url = null, IReadOnlyList<string>? SkippedEntries = null)
    {
        public IReadOnlyList<string> Skipped => SkippedEntries ?? [];
    }

    /// <summary>
    /// The publishing side of public previews (TASK-143, FEATURE-026 D23). Static files only: one folder of the project's
    /// workspace holding <c>index.html</c> is copied to <see cref="PreviewOptions.Path"/>, which a separate static server
    /// serves on the preview domain; KoboldLair itself serves nothing of it and runs no build. What is copied is regular
    /// files only (a symlink is skipped, never followed) and nothing whose name starts with a dot (<c>.git</c>, <c>.env</c>),
    /// within the caps or not at all. The address stays until Unpublish. The owner is reminded 30 days after a publish; a
    /// preview never expires on its own.
    /// </summary>
    public class PreviewService
    {
        /// <summary>Build output folders, checked before the workspace itself.</summary>
        private static readonly string[] SuggestedFolders = ["dist", "build", "public"];
        private const string SuffixAlphabet = "abcdefghijklmnopqrstuvwxyz0123456789";

        private readonly IProjectRepository _projects;
        private readonly PreviewOptions _options;
        private readonly TimeProvider _clock;

        public PreviewService(IProjectRepository projects, PreviewOptions options, TimeProvider? clock = null)
        {
            _projects = projects;
            _options = options;
            _clock = clock ?? TimeProvider.System;
        }

        /// <summary>Both the folder and the domain are set; until then nothing is published.</summary>
        public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.Path) && !string.IsNullOrWhiteSpace(_options.Domain);

        private DateTime Now => _clock.GetUtcNow().UtcDateTime;

        /// <summary>The preview's address.</summary>
        public string? UrlOf(ProjectPreview? preview) =>
            preview == null || string.IsNullOrWhiteSpace(_options.Domain) ? null : $"https://{preview.Name}.{_options.Domain!.Trim().Trim('.')}/";

        /// <summary>
        /// The folder a first publish suggests, relative to the workspace: the first of <c>dist</c>, <c>build</c>,
        /// <c>public</c> holding <c>index.html</c>, else the workspace itself ("") when it holds one, else null.
        /// </summary>
        public string? SuggestFolder(Project project)
        {
            var workspace = ProjectWorkspace.For(project);
            foreach (var folder in SuggestedFolders)
                if (File.Exists(System.IO.Path.Combine(workspace, folder, "index.html")))
                    return folder;
            return File.Exists(System.IO.Path.Combine(workspace, "index.html")) ? "" : null;
        }

        /// <summary>
        /// Copies <paramref name="folder"/> (relative to the workspace; null: the one used last, else the suggestion) as the
        /// project's preview, replacing the previous copy. Nothing changes when it is refused.
        /// </summary>
        public async Task<PreviewPublishResult> PublishAsync(string projectId, string? folder)
        {
            if (!IsConfigured)
                return new(PreviewOutcome.NotConfigured, "Previews are not set up on this server (KoboldLair:Previews:Path and Domain).");
            var project = _projects.GetById(projectId);
            if (project == null)
                return new(PreviewOutcome.NotFound, $"Project '{projectId}' not found.");

            var relative = (folder ?? project.Preview?.SourceFolder ?? SuggestFolder(project))?.Trim().Replace('\\', '/').Trim('/');
            if (relative == null)
                return new(PreviewOutcome.Refused, "No folder of the workspace holds an index.html; name the folder to publish.");

            var workspace = System.IO.Path.GetFullPath(ProjectWorkspace.For(project));
            var source = System.IO.Path.GetFullPath(System.IO.Path.Combine(workspace, relative));
            if (!IsInside(source, workspace))
                return new(PreviewOutcome.Refused, $"'{relative}' is outside the project's workspace.");
            if (LinkOnTheWay(workspace, source, project) is { } link)
                return new(PreviewOutcome.Refused, $"'{link}' is a link; a preview is published only from the workspace's own folders.");
            if (!Directory.Exists(source))
                return new(PreviewOutcome.Refused, $"The workspace has no folder '{relative}'.");
            if (!File.Exists(System.IO.Path.Combine(source, "index.html")))
                return new(PreviewOutcome.Refused, $"'{(relative.Length == 0 ? "the workspace" : relative)}' holds no index.html, so there is nothing to open.");

            var files = new List<(string Full, string Relative, long Length)>();
            var skipped = new List<string>();
            Collect(new DirectoryInfo(source), source, files, skipped);
            var bytes = files.Sum(f => f.Length);
            if (files.Count > _options.MaxFiles)
                return new(PreviewOutcome.Refused, $"{files.Count} files is more than a preview may hold ({_options.MaxFiles}).");
            if (bytes > _options.MaxBytes)
                return new(PreviewOutcome.Refused, $"{bytes:N0} bytes is more than a preview may hold ({_options.MaxBytes:N0}).");

            var name = project.Preview?.Name ?? NewName(project.Name);
            var root = System.IO.Path.GetFullPath(_options.Path!);
            Directory.CreateDirectory(root);
            var target = System.IO.Path.Combine(root, name);
            // Copied beside it first, then swapped in, so the server never serves half of a build
            var staging = System.IO.Path.Combine(root, $".staging-{name}-{Guid.NewGuid():N}");
            try
            {
                foreach (var file in files)
                {
                    var to = System.IO.Path.Combine(staging, file.Relative);
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(to)!);
                    File.Copy(file.Full, to);
                }
                Directory.CreateDirectory(staging); // an index.html alone still makes the folder
                if (Directory.Exists(target))
                    Directory.Delete(target, recursive: true);
                Directory.Move(staging, target);
            }
            finally
            {
                if (Directory.Exists(staging))
                    try { Directory.Delete(staging, recursive: true); } catch (IOException) { }
            }

            var now = Now;
            project.Preview = new ProjectPreview
            {
                Name = name,
                SourceFolder = relative,
                PublishedAt = now,
                Bytes = bytes,
                Files = files.Count,
                RemindAt = now.AddDays(_options.ReminderDays),
            };
            await _projects.UpdateAsync(project);
            var url = UrlOf(project.Preview)!;
            return new(PreviewOutcome.Published,
                $"Published {files.Count} file(s) ({bytes:N0} bytes) from '{(relative.Length == 0 ? "the workspace" : relative)}' at {url}" +
                (skipped.Count > 0 ? $"; left out: {string.Join(", ", skipped)}" : "") + ".",
                url, skipped);
        }

        /// <summary>Removes the project's preview; false when the project is gone. Unpublished already is fine.</summary>
        public async Task<bool> UnpublishAsync(string projectId)
        {
            var project = _projects.GetById(projectId);
            if (project == null)
                return false;
            await RemoveAsync(project);
            return true;
        }

        /// <summary>
        /// Removes <paramref name="project"/>'s preview files and record; a project being deleted calls this (deleting a
        /// project unpublishes it).
        /// </summary>
        public async Task RemoveAsync(Project project)
        {
            if (project.Preview == null)
                return;
            if (!string.IsNullOrWhiteSpace(_options.Path))
            {
                var target = System.IO.Path.Combine(System.IO.Path.GetFullPath(_options.Path), project.Preview.Name);
                if (Directory.Exists(target))
                    Directory.Delete(target, recursive: true);
            }
            project.Preview = null;
            await _projects.UpdateAsync(project);
        }

        /// <summary>Keep: the preview stays, and the owner is reminded again <see cref="PreviewOptions.ReminderDays"/> from now.</summary>
        public async Task<bool> KeepAsync(string projectId)
        {
            var project = _projects.GetById(projectId);
            if (project?.Preview == null)
                return false;
            project.Preview.RemindAt = Now.AddDays(_options.ReminderDays);
            await _projects.UpdateAsync(project);
            return true;
        }

        /// <summary>
        /// The projects whose preview is due for its reminder, each marked reminded, so it is returned once until Keep or a
        /// republish. The preview itself stays.
        /// </summary>
        public IReadOnlyList<Project> TakeDueReminders()
        {
            var now = Now;
            var due = _projects.GetAll().Where(p => p.Preview?.RemindAt is { } at && at <= now).ToList();
            foreach (var project in due)
            {
                project.Preview!.RemindAt = null;
                _projects.UpdateAsync(project).GetAwaiter().GetResult();
            }
            return due;
        }

        /// <summary>Regular files under <paramref name="directory"/>; symlinks and dot-entries are recorded as skipped.</summary>
        private static void Collect(DirectoryInfo directory, string root, List<(string, string, long)> files, List<string> skipped)
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                var relative = System.IO.Path.GetRelativePath(root, entry.FullName).Replace('\\', '/');
                if (entry.Name.StartsWith('.') || IsLink(entry))
                {
                    skipped.Add(relative);
                    continue;
                }
                if (entry is DirectoryInfo sub)
                    Collect(sub, root, files, skipped);
                else if (entry is FileInfo file)
                    files.Add((file.FullName, System.IO.Path.GetRelativePath(root, file.FullName), file.Length));
            }
        }

        /// <summary>
        /// The first link on the way from the workspace to <paramref name="source"/>, or null (TASK-349). A path under a link
        /// reads as inside the workspace while its files are elsewhere. The workspace folder itself counts when it is
        /// KoboldLair's, since a command can replace it; an imported project's source is the path its owner gave.
        /// </summary>
        private static string? LinkOnTheWay(string workspace, string source, Project project)
        {
            var own = System.IO.Path.GetFullPath(System.IO.Path.Combine(project.Paths.Output, "workspace"));
            if (string.Equals(workspace, own, StringComparison.OrdinalIgnoreCase) && IsLink(new DirectoryInfo(workspace)))
                return "workspace";
            var at = workspace;
            foreach (var part in System.IO.Path.GetRelativePath(workspace, source).Split(System.IO.Path.DirectorySeparatorChar))
            {
                at = System.IO.Path.Combine(at, part);
                if (part != "." && IsLink(new DirectoryInfo(at)))
                    return System.IO.Path.GetRelativePath(workspace, at).Replace('\\', '/');
            }
            return null;
        }

        /// <summary>A folder that does not exist is no link (its attributes read as every flag set).</summary>
        private static bool IsLink(FileSystemInfo entry) =>
            entry.LinkTarget != null || (entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReparsePoint));

        private static bool IsInside(string path, string root)
        {
            var relative = System.IO.Path.GetRelativePath(root, path);
            return relative == "." || (!relative.StartsWith("..") && !System.IO.Path.IsPathRooted(relative));
        }

        /// <summary>The project's name as a subdomain label and six random characters, so it cannot be guessed.</summary>
        private static string NewName(string projectName)
        {
            var slug = new StringBuilder();
            foreach (var c in projectName.ToLowerInvariant())
                slug.Append(char.IsAsciiLetterOrDigit(c) ? c : '-');
            var label = string.Join('-', slug.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
            if (label.Length > 40) label = label[..40].TrimEnd('-');
            if (label.Length == 0) label = "preview";
            return $"{label}-{RandomNumberGenerator.GetString(SuffixAlphabet, 6)}";
        }
    }
}
