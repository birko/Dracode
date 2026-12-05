using System.Reflection;
using Birko.Data.Models;
using DraCode.KoboldLair.Data.Entities;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Data;

/// <summary>
/// Every database names a store's records alike (TASK-247): MongoDB, Cosmos and Elasticsearch read only .NET's
/// <c>[Table]</c> (through Birko's <c>StorageName.Of</c>), the SQL stores read it too, so every entity carries .NET's
/// attribute and never Birko's SQL one (on which MongoDB fell back to the class name, e.g. <c>ServiceKeyEntity</c>).
/// </summary>
public class StoredNamesTests
{
    private static IEnumerable<Type> Entities() => typeof(ProjectEntity).Assembly.GetTypes()
        .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(AbstractModel).IsAssignableFrom(t)
                    && t.Namespace == typeof(ProjectEntity).Namespace);

    [Fact]
    public void Every_entitys_collection_name_is_its_SQL_table_name()
    {
        var entities = Entities().ToList();
        entities.Should().HaveCountGreaterThanOrEqualTo(13);

        var differing = entities
            .Select(t => (t.Name, Sql: Birko.Data.SQL.DataBase.LoadTable(t).Name, Collection: StorageName.Of(t)))
            .Where(n => n.Sql != n.Collection)
            .Select(n => $"{n.Name}: table {n.Sql}, collection {n.Collection}")
            .ToList();

        differing.Should().BeEmpty("MongoDB, Cosmos and Elasticsearch name a store's records as the SQL stores do");
    }

    [Fact]
    public void No_entity_carries_Birkos_SQL_table_attribute()
    {
        var onSqlAttribute = Entities()
            .Where(t => t.GetCustomAttributes(inherit: false).Any(a => a.GetType().FullName == "Birko.Data.SQL.Attributes.Table"))
            .Select(t => t.Name)
            .ToList();

        onSqlAttribute.Should().BeEmpty("only .NET's [Table] names the collection on every database");
    }

    [Theory]
    [InlineData(typeof(ServiceKeyEntity), "service_keys")]
    [InlineData(typeof(ProjectEntity), "projects")]
    [InlineData(typeof(TaskEntity), "tasks")]
    public void The_known_tables_keep_their_names(Type entity, string table)
    {
        StorageName.Of(entity).Should().Be(table);
        Birko.Data.SQL.DataBase.LoadTable(entity).Name.Should().Be(table, "an existing SQL database is read as it is");
    }
}
