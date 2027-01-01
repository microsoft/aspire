// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.EntityFrameworkCore.Tests.TestServices;

internal sealed class FakeDbConnection : DbConnection
{
    private ConnectionState _state = ConnectionState.Closed;
    private string _connectionString = string.Empty;

    public IReadOnlyList<string> AppliedMigrationIds { get; init; } = [];
    public Exception? ExceptionOnOpen { get; init; }
    public Exception? ExceptionOnExecute { get; init; }
    public TimeSpan? OpenDelay { get; init; }
    public List<string> ExecutedCommands { get; } = [];
    public int? LastCommandTimeout { get; private set; }

    [AllowNull]
    public override string ConnectionString
    {
        get => _connectionString;
        set => _connectionString = value ?? string.Empty;
    }

    public override string Database => "testdb";
    public override string DataSource => "localhost";
    public override string ServerVersion => "1.0";
    public override ConnectionState State => _state;

    public override void Open()
    {
        if (ExceptionOnOpen is not null)
        {
            throw ExceptionOnOpen;
        }

        _state = ConnectionState.Open;
    }

    public override async Task OpenAsync(CancellationToken cancellationToken)
    {
        if (OpenDelay is { } delay)
        {
            await Task.Delay(delay, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        Open();
    }

    public override void Close() => _state = ConnectionState.Closed;

    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();

    protected override DbCommand CreateDbCommand() => new FakeDbCommand(this);

    private sealed class FakeDbCommand(FakeDbConnection connection) : DbCommand
    {
        private string _commandText = string.Empty;

        [AllowNull]
        public override string CommandText
        {
            get => _commandText;
            set => _commandText = value ?? string.Empty;
        }

        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbParameterCollection DbParameterCollection { get; } = new EmptyParameterCollection();
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }
        public override int ExecuteNonQuery() => throw new NotSupportedException();
        public override object? ExecuteScalar() => throw new NotSupportedException();
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            connection.LastCommandTimeout = CommandTimeout;
            connection.ExecutedCommands.Add(CommandText);

            if (connection.ExceptionOnExecute is not null)
            {
                throw connection.ExceptionOnExecute;
            }

            return new FakeStringDataReader(connection.AppliedMigrationIds);
        }

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(ExecuteDbDataReader(behavior));
        }

        private sealed class EmptyParameterCollection : DbParameterCollection
        {
            public override int Count => 0;
            public override object SyncRoot { get; } = new();
            public override int Add(object value) => throw new NotSupportedException();
            public override void AddRange(Array values) => throw new NotSupportedException();
            public override void Clear() { }
            public override bool Contains(object value) => false;
            public override bool Contains(string value) => false;
            public override void CopyTo(Array array, int index) { }
            public override IEnumerator GetEnumerator() => Array.Empty<DbParameter>().GetEnumerator();
            public override int IndexOf(object value) => -1;
            public override int IndexOf(string parameterName) => -1;
            public override void Insert(int index, object value) => throw new NotSupportedException();
            public override void Remove(object value) => throw new NotSupportedException();
            public override void RemoveAt(int index) => throw new NotSupportedException();
            public override void RemoveAt(string parameterName) => throw new NotSupportedException();
            protected override DbParameter GetParameter(int index) => throw new ArgumentOutOfRangeException(nameof(index));
            protected override DbParameter GetParameter(string parameterName) => throw new KeyNotFoundException();
            protected override void SetParameter(int index, DbParameter value) => throw new NotSupportedException();
            protected override void SetParameter(string parameterName, DbParameter value) => throw new NotSupportedException();
        }
    }

    private sealed class FakeStringDataReader(IReadOnlyList<string> values) : DbDataReader
    {
        private int _index = -1;

        public override int FieldCount => 1;
        public override bool HasRows => values.Count > 0;
        public override bool IsClosed => false;
        public override int RecordsAffected => -1;
        public override int Depth => 0;
        public override object this[int ordinal] => values[_index];
        public override object this[string name] => values[_index];

        public override bool Read()
        {
            _index++;
            return _index < values.Count;
        }

        public override Task<bool> ReadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Read());
        }

        public override string GetString(int ordinal) => values[_index];
        public override bool IsDBNull(int ordinal) => values[_index] is null;
        public override bool NextResult() => false;
        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override byte GetByte(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal) => "string";
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override IEnumerator GetEnumerator() => throw new NotSupportedException();
        public override Type GetFieldType(int ordinal) => typeof(string);
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override int GetInt32(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => throw new NotSupportedException();
        public override string GetName(int ordinal) => "MigrationId";
        public override int GetOrdinal(string name) => 0;
        public override object GetValue(int ordinal) => values[_index];
        public override int GetValues(object[] valuesArray) => throw new NotSupportedException();
    }
}

internal sealed class FakeDbException(string message) : DbException(message);

internal sealed class TestProviderDatabaseResource(
    string name,
    string connectionString,
    string? uri = null,
    string? jdbcConnectionString = null) : Resource(name), IResourceWithConnectionString
{
    public ReferenceExpression ConnectionStringExpression =>
        ReferenceExpression.Create($"{connectionString}");

    IEnumerable<KeyValuePair<string, ReferenceExpression>> IResourceWithConnectionString.GetConnectionProperties()
    {
        if (uri is not null)
        {
            yield return new("Uri", ReferenceExpression.Create($"{uri}"));
        }

        if (jdbcConnectionString is not null)
        {
            yield return new("JdbcConnectionString", ReferenceExpression.Create($"{jdbcConnectionString}"));
        }
    }
}

internal sealed record MigrationSpec(
    string TypeName,
    string? MigrationId,
    string? DbContextTypeName,
    bool IsAbstract = false,
    bool IsGeneric = false);

/// <summary>
/// Emits real PE .NET assemblies on disk containing EF Core <c>[Migration]</c> and <c>[DbContext]</c>
/// custom attributes using <see cref="PersistedAssemblyBuilder"/> so metadata inspection is tested
/// against actual ECMA-335 metadata blobs.
/// </summary>
internal static class TestMigrationAssemblyBuilder
{
    public static string CreateAssembly(string outputPath, string assemblyName, params MigrationSpec[] migrations)
    {
        var ab = new PersistedAssemblyBuilder(
            new AssemblyName(assemblyName),
            typeof(object).Assembly);
        var mb = ab.DefineDynamicModule(assemblyName + ".dll");

        // Define attribute types matching EF Core's exact full names and constructor signatures.
        var migrationAttrBuilder = mb.DefineType(
            "Microsoft.EntityFrameworkCore.Migrations.MigrationAttribute",
            TypeAttributes.Public | TypeAttributes.Sealed,
            typeof(Attribute));
        var migrationAttrCtor = migrationAttrBuilder.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            [typeof(string)]);
        var migrationIl = migrationAttrCtor.GetILGenerator();
        migrationIl.Emit(OpCodes.Ret);
        migrationAttrBuilder.CreateType();

        var dbContextAttrBuilder = mb.DefineType(
            "Microsoft.EntityFrameworkCore.Infrastructure.DbContextAttribute",
            TypeAttributes.Public | TypeAttributes.Sealed,
            typeof(Attribute));
        var dbContextAttrCtor = dbContextAttrBuilder.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            [typeof(Type)]);
        var dbContextIl = dbContextAttrCtor.GetILGenerator();
        dbContextIl.Emit(OpCodes.Ret);
        dbContextAttrBuilder.CreateType();

        // Create synthetic DbContext types in this assembly for each distinct DbContext name requested.
        var contextTypes = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var contextName in migrations
            .Select(m => m.DbContextTypeName)
            .Where(name => !string.IsNullOrEmpty(name))
            .Distinct(StringComparer.Ordinal))
        {
            contextTypes[contextName!] = DefineContextType(mb, contextName!);
        }

        foreach (var spec in migrations)
        {
            var attrs = TypeAttributes.Public | TypeAttributes.Class;
            if (spec.IsAbstract)
            {
                attrs |= TypeAttributes.Abstract;
            }

            var typeBuilder = mb.DefineType(spec.TypeName, attrs, typeof(object));
            if (spec.IsGeneric)
            {
                typeBuilder.DefineGenericParameters("T");
            }

            if (spec.MigrationId is not null)
            {
                typeBuilder.SetCustomAttribute(new CustomAttributeBuilder(migrationAttrCtor, [spec.MigrationId]));
            }

            if (spec.DbContextTypeName is not null)
            {
                typeBuilder.SetCustomAttribute(new CustomAttributeBuilder(dbContextAttrCtor, [contextTypes[spec.DbContextTypeName]]));
            }

            typeBuilder.CreateType();
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        ab.Save(outputPath);
        return outputPath;
    }

    private static Type DefineContextType(ModuleBuilder mb, string fullTypeName)
    {
        var plusIndex = fullTypeName.IndexOf('+');
        if (plusIndex > 0)
        {
            var outerName = fullTypeName[..plusIndex];
            var innerName = fullTypeName[(plusIndex + 1)..];
            var outerBuilder = mb.DefineType(outerName, TypeAttributes.Public | TypeAttributes.Class, typeof(object));
            var innerBuilder = outerBuilder.DefineNestedType(innerName, TypeAttributes.NestedPublic | TypeAttributes.Class, typeof(object));
            var innerType = innerBuilder.CreateType();
            outerBuilder.CreateType();
            return innerType;
        }

        var contextBuilder = mb.DefineType(fullTypeName, TypeAttributes.Public | TypeAttributes.Class, typeof(object));
        return contextBuilder.CreateType();
    }
}
