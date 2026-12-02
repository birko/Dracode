using Birko.AI.Resilience.Data.Models;
using Birko.AI.Resilience.Data.Stores;
using Birko.AI.Resilience.Services;
using Birko.AI.Resilience.Stores;
using Birko.Data.Models;
using Birko.Data.Stores;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Data
{
    /// <summary>
    /// The resilience stores on the configured database (TASK-128, Birko TASK-530): the provider circuit breaker keeps
    /// its state in <c>AiCircuitBreakerStates</c>, one row per provider, so a circuit opened before a restart stays open;
    /// usage records are in <c>AiUsageRecords</c>, every total a database aggregate.
    /// </summary>
    public static class ResilienceStores
    {
        /// <summary>
        /// The usage repository over <paramref name="factory"/>'s database. The usage DraCode recorded before TASK-128 (its
        /// own <c>usage_records</c> table, a <c>UsageRecordEntity</c> collection on MongoDB) is dropped: the person chose to
        /// start fresh. Dropping what is already gone does nothing, so every start may ask.
        /// </summary>
        public static async Task<IUsageRepository> UsageAsync(IStoreFactory factory, CancellationToken ct = default)
        {
            await factory.GetAsyncStore<LegacyUsageTable>().DestroyAsync(ct);
            await factory.GetAsyncStore<LegacyUsageCollection>().DestroyAsync(ct);
            await factory.CreateSchemaForAsync<UsageRecordModel>(ct);
            return new StoreUsageRepository(factory.GetAsyncStore<UsageRecordModel>());
        }

        /// <summary>The table DraCode's own usage records were in on SQL, before TASK-128. Only ever dropped.</summary>
        [System.ComponentModel.DataAnnotations.Schema.Table("usage_records")]
        private sealed class LegacyUsageTable : AbstractModel;

        /// <summary>The collection the same records were in on MongoDB (named after the class). Only ever dropped.</summary>
        [System.ComponentModel.DataAnnotations.Schema.Table("UsageRecordEntity")]
        private sealed class LegacyUsageCollection : AbstractModel;

        /// <summary>A circuit breaker over <paramref name="factory"/>'s database, its stored state loaded.</summary>
        public static async Task<ProviderCircuitBreaker> CircuitBreakerAsync(IStoreFactory factory, ILogger? logger = null,
            CancellationToken ct = default)
        {
            await factory.CreateSchemaForAsync<CircuitBreakerStateModel>(ct);
            var breaker = new ProviderCircuitBreaker(store: new StoreCircuitBreakerStore(factory.GetAsyncStore<CircuitBreakerStateModel>()),
                logger: logger);
            await breaker.LoadPersistedStateAsync(ct);
            return breaker;
        }
    }
}
