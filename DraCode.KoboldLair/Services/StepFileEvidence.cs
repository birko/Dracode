using Birko.AI.Orchestration.Models;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// Whether the files a plan step names show its work (TASK-283, CR-5). Birko's validators only ask that a file to
    /// create exists, so on a reopened or resumed task, whose files are already there, a step passed with no work done.
    /// Here every named file must exist and not be empty, and, where it matters, have been written since the step started.
    /// </summary>
    public static class StepFileEvidence
    {
        /// <summary>
        /// How much earlier than the step's start a file's write time may read and still count as written during it: the
        /// file system stamps times from a coarse clock tick, so a file written just after the start can read as before it.
        /// A reopened task's files are minutes or days older.
        /// </summary>
        public static readonly TimeSpan ClockSlack = TimeSpan.FromSeconds(2);

        /// <summary>
        /// What is wrong with the step's files, one line each; empty when they show its work or it names none.
        /// </summary>
        /// <param name="writtenThisRun">
        /// Also require each file written since the step's <see cref="ImplementationStep.StartedAt"/>: the check for
        /// completing a step on the model's behalf, never for the model's own word (a step it finished in an earlier run
        /// may be marked now).
        /// </param>
        public static List<string> Problems(ImplementationStep step, string? workingDirectory, bool writtenThisRun)
        {
            var problems = new List<string>();
            foreach (var file in step.FilesToCreate.Concat(step.FilesToModify).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var path = Path.IsPathRooted(file) ? file : Path.Combine(workingDirectory ?? "", file);
                var info = new FileInfo(path);
                if (!info.Exists)
                    problems.Add($"{file} does not exist");
                else if (info.Length == 0 || IsBlank(path))
                    problems.Add($"{file} is empty");
                // A step never started (a revised plan's new step) cannot show its files were written for it
                else if (writtenThisRun && (step.StartedAt is not { } started || info.LastWriteTimeUtc < started - ClockSlack))
                    problems.Add($"{file} was not written during this step");
            }
            return problems;
        }

        private static bool IsBlank(string path)
        {
            try
            {
                // Large files are not read whole: a file this size holds something
                return new FileInfo(path).Length <= 4096 && string.IsNullOrWhiteSpace(File.ReadAllText(path));
            }
            catch (IOException)
            {
                return false; // unreadable is not shown empty; the existence check stands
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
