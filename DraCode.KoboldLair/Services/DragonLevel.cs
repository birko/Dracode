using Birko.AI.Providers;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Models.Tasks;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// Dragon's level of the question chain, the last before the person (TASK-206, FEATURE-078 D19): Dragon answers only
    /// from the project's specification and the decisions already answered in the project, quoting them; never from its
    /// own judgement. A question neither settles reaches the person, asking them to define it.
    /// </summary>
    public sealed class DragonLevel : QuotedAnswerLevel
    {
        /// <summary>What the card tells the person about a question Dragon could not settle.</summary>
        public const string DefineNote =
            "The specification does not cover this, so your answer defines it.";

        private readonly Func<string, string?> _specificationFor;
        private readonly SqlPendingDecisionRepository? _decisions;
        private readonly Func<string, string, string, Task>? _recordDefinition;

        /// <param name="specificationFor">The project's specification text, or null when it has none.</param>
        /// <param name="decisions">The decision store, for the decisions already answered in the project.</param>
        /// <param name="providerFor">The model Dragon answers with for a project; null leaves only earlier answers.</param>
        /// <param name="recordDefinition">
        /// Writes what the person defined into the project's specification: (projectId, question, answer) (TASK-207). Null
        /// records nothing.
        /// </param>
        public DragonLevel(Func<string, string?> specificationFor, SqlPendingDecisionRepository? decisions,
            Func<string, ILlmProvider?> providerFor, ILogger? logger = null, Func<string, string, string, Task>? recordDefinition = null,
            Func<string, string?>? projectFolderFor = null)
            : base(providerFor, logger)
        {
            _projectFolderFor = projectFolderFor;
            _specificationFor = specificationFor;
            _decisions = decisions;
            _recordDefinition = recordDefinition;
        }

        public override QuestionLevel Level => QuestionLevel.Dragon;

        protected override (string Role, string Sources, string Otherwise) Prompt => (
            "Dragon 🐉, who speaks for the person who owns the project",
            "the project's specification, the decisions already recorded in it, and its features' decisions",
            "the person, who will define it");

        protected override string SourceLabel => "the specification or a recorded decision";

        /// <summary>The project's folder, where its features' decision ledgers are kept (TASK-239); null leaves them out.</summary>
        private readonly Func<string, string?>? _projectFolderFor;

        protected override async Task<LevelSources?> SourcesAsync(ChainQuestion question)
        {
            var specification = _specificationFor(question.ProjectId);
            var ledger = _projectFolderFor == null ? null : await OverseerLevel.LedgerAsync(_projectFolderFor(question.ProjectId));
            var answered = _decisions == null
                ? new List<(string Question, string Answer)>()
                : (await _decisions.GetAnsweredForProjectAsync(question.ProjectId))
                    .Select(d => (PendingDecisionNotification.QuestionText(d), d.Resolution!))
                    .ToList();
            if (string.IsNullOrWhiteSpace(specification) && answered.Count == 0 && ledger == null)
                return null;

            var text = $"### Specification\n{specification}\n";
            if (answered.Count > 0)
                text += "\n### Recorded decisions\n" + string.Join("\n", answered.Select(a => $"- Q: {a.Item1}\n  A: {a.Item2}")) + "\n";
            if (ledger != null)
                text += "\n" + ledger;
            return new LevelSources(text, answered);
        }

        public override string? NoteForPerson(ChainQuestion question) => DefineNote;

        /// <summary>
        /// The person's answer to a question Dragon passed on defines what the specification lacked (TASK-207, D20): it is
        /// written into the specification, so the next such question is answered from it. Only when Dragon declined, which the
        /// stored card's note says (it outlives a restart), or when the person overturned Dragon's own answer: a question Dragon
        /// could not check may be covered already (TASK-392).
        /// </summary>
        public override async Task OnAnsweredAsync(ChainQuestion question, string answer, QuestionLevel answeredBy,
            CancellationToken cancellationToken)
        {
            if (answeredBy != QuestionLevel.Person || _recordDefinition == null || string.IsNullOrWhiteSpace(answer))
                return;
            if (!question.Overturned && question.Question.Context?.Contains(DefineNote, StringComparison.Ordinal) != true)
                return;
            await _recordDefinition(question.ProjectId, question.Question.Question, answer);
            Logger?.LogInformation("The person's answer to \"{Question}\" was written into project {ProjectId}'s specification",
                question.Question.Question, question.ProjectId);
        }
    }
}
