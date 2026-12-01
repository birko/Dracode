namespace DraCode.KoboldLair.Services
{
    /// <summary>Where <see cref="RunRegistry"/> keeps its run records across a restart (TASK-185).</summary>
    public interface IRunStore
    {
        /// <summary>Every stored run.</summary>
        Task<IReadOnlyList<RunRegistry.RunRecord>> LoadAllAsync();

        /// <summary>Stores the run's record, replacing the one with the same run id.</summary>
        Task UpsertAsync(RunRegistry.RunRecord run);

        /// <summary>Deletes the run's record; nothing happens for a run not stored.</summary>
        Task DeleteAsync(Guid runId);
    }
}
