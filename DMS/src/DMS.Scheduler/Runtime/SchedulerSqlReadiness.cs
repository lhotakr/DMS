using DMS.Core.Scheduling;
using DMS.Integration.Mes.Database;
using Microsoft.Data.SqlClient;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace DMS.Scheduler.Runtime;

/// <summary>Read-only MES dependency test performed in the scheduler process itself.</summary>
public sealed class SchedulerSqlReadiness
{
    private readonly MesDatabaseConnectionSettings _settings;
    private readonly Action<string> _log;
    private string? _lastResult;
    private DateTime _nextProbeUtc;
    private string? _cachedError;
    private bool _hasResult;
    private SchedulerDependencyStatus? _status;
    public SchedulerDependencyStatus? Status => Volatile.Read(ref _status);

    public SchedulerSqlReadiness(MesDatabaseConnectionSettings settings, Action<string> log)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    private static string Account()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return identity.Name;
            }
            catch (Exception) { /* Diagnostic identity lookup must not block SQL itself. */ }
        }
        return Environment.UserDomainName + "\\" + Environment.UserName;
    }

    internal static string Category(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current.HResult == unchecked((int)0x80090322) ||
                current.Message.Contains("SSPI context", StringComparison.OrdinalIgnoreCase))
                return "WINDOWS_AUTH_SSPI";
            if (current is SqlException sql && sql.Errors.Cast<SqlError>().Any(e => e.Number == 18456))
                return "SQL_LOGIN_DENIED";
        }
        return "SQL_CONNECTION_OR_READ";
    }

    // Only the startup path and serial automatic worker call this instance,
    // never concurrent callers. Briefly cache *failures* to avoid a connection
    // storm when several reports become due at the same moment.
    public async Task<string?> CheckAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_hasResult && _cachedError != null && DateTime.UtcNow < _nextProbeUtc)
            return _cachedError;

        var account = Account();
        string context = $"Host={Environment.MachineName}; Account={account}; " +
            $"Server={_settings.Server}; Database={_settings.Database}; Authentication=WindowsIntegrated";
        try
        {
            _settings.Normalize();
            context += $"; EffectiveServer={_settings.ResolveServer()}";
            if (!_settings.IsEnabled)
                throw new InvalidOperationException("MES SQL is disabled.");
            if (!Regex.IsMatch(_settings.ReportingSchema, @"^[A-Za-z_][A-Za-z0-9_]*$"))
                throw new InvalidDataException("Invalid MES reporting schema.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            await using var connection = await new MesSqlConnectionFactory().OpenAsync(_settings, timeout.Token);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = Math.Min(30, _settings.CommandTimeoutSeconds);
            command.CommandText = $"SELECT TOP (1) 1 FROM [{_settings.ReportingSchema}].[DimWorkcenter];";
            _ = await command.ExecuteScalarAsync(timeout.Token);
            command.CommandText = """
                SELECT ORIGINAL_LOGIN(), SUSER_SNAME(),
                       CONVERT(nvarchar(32), CONNECTIONPROPERTY('auth_scheme')), DB_NAME();
                """;
            string login = "Unknown", effective = "Unknown", authScheme = "Unknown", database = _settings.Database;
            await using (var reader = await command.ExecuteReaderAsync(timeout.Token))
            {
                if (await reader.ReadAsync(timeout.Token))
                {
                    string Value(int i) => reader.IsDBNull(i) ? "Unknown" : Convert.ToString(reader.GetValue(i)) ?? "Unknown";
                    login = Value(0); effective = Value(1); authScheme = Value(2); database = Value(3);
                }
            }
            var result = $"SQL_PREFLIGHT_OK {context}; Login={login}; EffectiveLogin={effective}; AuthScheme={authScheme}; ActualDatabase={database}";
            if (!string.Equals(_lastResult, result, StringComparison.Ordinal))
                _log(result);
            _lastResult = result;
            _cachedError = null;
            Volatile.Write(ref _status, new SchedulerDependencyStatus(true, DateTime.UtcNow, null));
            _hasResult = true;
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var category = Category(ex);
            var error = $"MES SQL preflight blocked ({category}). {context}; {SchedulerFailureDetails.Summary(ex)}";
            if (!string.Equals(_lastResult, error, StringComparison.Ordinal))
            {
                _log($"SQL_PREFLIGHT_FAILED {error}");
                if (category == "WINDOWS_AUTH_SSPI")
                    _log("SQL_PREFLIGHT_HINT Verify SQL DNS/FQDN, SQL instance SPN ownership and the Windows service account with IT. No authentication or TLS fallback.");
            }
            _lastResult = error;
            _cachedError = error;
            Volatile.Write(ref _status, new SchedulerDependencyStatus(false, DateTime.UtcNow, error));
            _hasResult = true;
            _nextProbeUtc = DateTime.UtcNow.AddSeconds(30);
            return error;
        }
    }
}
