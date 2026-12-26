using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace GrayMoon.App.Data;

/// <summary>
/// Inserts many rows of one table with one prepared command, where <c>SaveChanges</c> would hold the write lease for too
/// long: it builds its commands while the transaction is open. The columns, their names and their conversions come from
/// the EF model, so a column added to the entity is written too. The database gives the id. Take the values before the
/// transaction begins, then <see cref="Prepare"/> in it.
/// </summary>
internal sealed class PreparedInsert<TEntity> where TEntity : class
{
    private readonly IProperty[] _properties;

    public PreparedInsert(DbContext db)
    {
        var entity = db.Model.FindEntityType(typeof(TEntity)) ?? throw new InvalidOperationException($"{typeof(TEntity).Name} is not in the model.");
        var key = entity.FindPrimaryKey()!.Properties.Single();
        _properties = [.. entity.GetProperties().Where(p => p != key)];
        // These would be lost without a word.
        if (_properties.FirstOrDefault(p => p.PropertyInfo is null || p.ValueGenerated != ValueGenerated.Never) is { } property)
            throw new InvalidOperationException($"{typeof(TEntity).Name}.{property.Name} has no value of its own to insert.");

        var sql = db.GetService<ISqlGenerationHelper>();
        Columns = [.. _properties.Select(p => p.GetColumnName())];
        CommandText = $"INSERT INTO {sql.DelimitIdentifier(entity.GetTableName()!)} ({string.Join(", ", Columns.Select(sql.DelimitIdentifier))}) "
            + $"VALUES ({string.Join(", ", _properties.Select((_, i) => ParameterName(i)))})";
    }

    public IReadOnlyList<string> Columns { get; }
    public string CommandText { get; }

    /// <summary>What the database stores for <paramref name="row"/>, in the order of <see cref="Columns"/>.</summary>
    public object?[] ValuesOf(TEntity row) => [.. _properties.Select(p =>
        p.PropertyInfo!.GetValue(row) is { } value ? p.GetTypeMapping().Converter?.ConvertToProvider(value) ?? value : null)];

    /// <summary>Where the value of a property is in <see cref="ValuesOf"/>, for one that is known only after another insert.</summary>
    public int IndexOf(string propertyName) => Array.FindIndex(_properties, p => p.Name == propertyName) is >= 0 and var index
        ? index : throw new ArgumentException($"{typeof(TEntity).Name} has no column for {propertyName}.", nameof(propertyName));

    /// <summary>The command, for the open transaction of <paramref name="db"/>: that one holds the write lease.</summary>
    public Command Prepare(DbContext db)
    {
        var transaction = db.Database.CurrentTransaction?.GetDbTransaction() ?? throw new InvalidOperationException("A transaction must be open.");
        var insert = transaction.Connection!.CreateCommand();
        var lastId = transaction.Connection.CreateCommand();
        var command = new Command(insert, lastId);
        try
        {
            insert.Transaction = lastId.Transaction = transaction;
            insert.CommandText = CommandText;
            lastId.CommandText = "SELECT last_insert_rowid()";
            for (var i = 0; i < _properties.Length; i++)
                insert.Parameters.Add(_properties[i].GetRelationalTypeMapping().CreateParameter(insert, ParameterName(i), null, nullable: true));
            insert.Prepare();
            return command;
        }
        catch
        {
            command.Dispose();
            throw;
        }
    }

    private static string ParameterName(int index) => $"@p{index}";

    internal sealed class Command(DbCommand insert, DbCommand lastId) : IDisposable
    {
        /// <summary>Not asynchronous, because SQLite is not.</summary>
        public void Insert(object?[] values)
        {
            for (var i = 0; i < values.Length; i++)
                insert.Parameters[i].Value = values[i] ?? DBNull.Value;
            insert.ExecuteNonQuery();
        }

        /// <summary>The id of the row that was inserted last on this connection, by any command.</summary>
        public long ReadLastId() => (long)lastId.ExecuteScalar()!;

        public void Dispose()
        {
            lastId.Dispose();
            insert.Dispose();
        }
    }
}
