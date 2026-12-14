using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Threading.Tasks;

namespace NimBus.MessageStore.SqlServer;

/// <summary>
/// Shared plumbing handed from <see cref="SqlServerMessageStore"/> to the carved-out
/// concern stores: connection opening (with exception translation), defensive
/// bracket-quoting of table names, the configured command timeout, and logging.
/// </summary>
internal sealed class SqlServerStoreContext
{
    public required Func<Task<SqlConnection>> Open { get; init; }

    public required Func<string, string> Table { get; init; }

    public required int CommandTimeout { get; init; }

    public ILogger Logger { get; init; } = NullLogger.Instance;
}
