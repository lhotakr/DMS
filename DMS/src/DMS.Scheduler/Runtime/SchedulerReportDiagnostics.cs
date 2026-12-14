using ClosedXML.Excel;
using DMS.Core.Scheduling;
using DMS.Core.Sap;
using DMS.Integration.Mes.Database;
using DMS.Scheduler.Configuration;
using DMS.Scheduler.Reports;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;

namespace DMS.Scheduler.Runtime;

internal static class SchedulerReportDiagnostics
{
    private static void Version(Assembly assembly)
    {
        var name = assembly.GetName();
        Console.WriteLine($"ASSEMBLY {name.Name} {name.Version}; Product={assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion}");
    }

    private static void Failure(string stage, Exception ex)
    {
        Console.WriteLine($"DIAG_FAIL Stage={stage}; Error={SchedulerFailureDetails.Summary(ex)}");
        Console.WriteLine($"DIAG_STACK Stage={stage}; {SchedulerFailureDetails.Stack(ex)}");
    }

    public static async Task<int> RunAsync(SchedulerSettings settings)
    {
        Console.WriteLine($"DIAG_START Environment={settings.EnvironmentName}; Host={Environment.MachineName}; Account={Environment.UserDomainName}\\{Environment.UserName}; Runtime={RuntimeInformation.FrameworkDescription}; Architecture={RuntimeInformation.ProcessArchitecture}");
        Console.WriteLine("Checks run under the current process account, NOT a remote service. No reports are delivered.");
        var failed = false;
        try
        {
            Version(typeof(SchedulerReportDiagnostics).Assembly);
            Version(typeof(ScheduledJobRunner).Assembly);
            Version(typeof(Microsoft.Data.SqlClient.SqlConnection).Assembly);
            Version(typeof(XLWorkbook).Assembly);
        }
        catch (Exception ex) { Failure("Assemblies", ex); failed = true; }
        try
        {
            SchedulerStorageRecovery.VerifyRequiredFiles(settings);
            Console.WriteLine("DIAG_OK Stage=RequiredFiles");
        }
        catch (Exception ex) { Failure("RequiredFiles", ex); failed = true; }
        try
        {
            var mes = LoadMes(settings);
            Console.WriteLine($"SQL_TARGET Server={mes.Server}; Database={mes.Database}; Schema={mes.ReportingSchema}; Authentication=WindowsIntegrated");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await using var connection = await new MesSqlConnectionFactory().OpenAsync(mes, timeout.Token);
            Console.WriteLine("DIAG_OK Stage=SqlOpen");
            await using var command = connection.CreateCommand();
            command.CommandTimeout = Math.Min(30, mes.CommandTimeoutSeconds);
            var schema = mes.ReportingSchema;
            if (string.IsNullOrWhiteSpace(schema) || !System.Text.RegularExpressions.Regex.IsMatch(schema, @"^[A-Za-z_][A-Za-z0-9_]*$"))
                throw new InvalidDataException("Invalid reporting schema identifier.");
            command.CommandText = $"SELECT TOP (1) 1 FROM [{schema}].[DimWorkcenter];";
            await command.ExecuteScalarAsync(timeout.Token);
            Console.WriteLine("DIAG_OK Stage=SqlRead");
        }
        catch (Exception ex) { Failure("Sql", ex); failed = true; }
        try
        {
            TestWorkbook();
            Console.WriteLine("DIAG_OK Stage=Workbook");
        }
        catch (Exception ex) { Failure("Workbook", ex); failed = true; }
        Console.WriteLine(failed ? "DIAG_FAILED" : "DIAG_OK");
        return failed ? 5 : 0;
    }

    private static MesDatabaseConnectionSettings LoadMes(SchedulerSettings settings)
    {
        var mes = new MesDatabaseSettingsService().LoadRequired(settings.MesDatabaseSettingsPath);
        if (!mes.IsEnabled) throw new InvalidOperationException("MES database connection is disabled.");
        return mes;
    }

    // Use the same ClosedXML operations that are shared by production reports.
    internal static void TestWorkbook()
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Diagnostic");
        sheet.Cell(1, 1).Value = "DMS";
        sheet.Cell(2, 1).Value = 42;
        sheet.RangeUsed()!.SetAutoFilter();
        sheet.ColumnsUsed().AdjustToContents();
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        stream.Position = 0;
        using var reopened = new XLWorkbook(stream);
        if (reopened.Worksheet(1).Cell(2, 1).GetValue<int>() != 42)
            throw new InvalidDataException("Workbook roundtrip failed.");
    }

    public static async Task<int> ProbeAsync(SchedulerSettings settings, ScheduledJobDefinition job, string? time)
    {
        var zone = SchedulerTimeZone.Resolve(job.TimeZoneId);
        var scheduled = time is null
            ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone)
            : DateTime.ParseExact(time, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None);
        scheduled = DateTime.SpecifyKind(scheduled, DateTimeKind.Unspecified);
        Console.WriteLine($"PROBE_START Id={job.Id}; ScheduledLocal={scheduled:O}; TimeZone={zone.Id}; NoDelivery=True");
        try
        {
            SchedulerStorageRecovery.VerifyRequiredFiles(settings);
            var mes = LoadMes(settings);
            var templates = SchedulerStateFiles.Read<ScheduledReportTemplateFile>(settings.TemplatesPath);
            var template = templates.Templates.SingleOrDefault(t => string.Equals(t.Id, job.TemplateId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("Published report template not found.");
            if (!string.Equals(template.Source, "MES06", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("PROBE supports MES06 templates only.");
            // No runner, no delivery providers, no shared locks/history or output files.
            var report = new Mes06ScheduledReport(mes, new SapStoragePaths(settings.DataRoot).SapMaterialsFilePath, Console.WriteLine);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var result = await report.GenerateAsync(new ReportGenerationContext
            {
                Job = job, Template = template, ScheduledAtLocal = scheduled, StartedAtUtc = DateTime.UtcNow
            }, timeout.Token);
            Console.WriteLine($"PROBE_OK Report={result.ReportCode}; Rows={result.RowCount}; Bytes={result.Content.Length}; NoDelivery=True");
            return 0;
        }
        catch (Exception ex) { Failure("Probe", ex); return 5; }
    }

    public static int SelfTest()
    {
        var exception = new System.Reflection.TargetInvocationException(new InvalidOperationException("DMS_TEST_INNER"));
        var summary = SchedulerFailureDetails.Summary(exception);
        if (!summary.Contains("TargetInvocationException") || !summary.Contains("DMS_TEST_INNER"))
            throw new InvalidOperationException("Nested exception test failed.");
        var aggregate = new AggregateException(new InvalidOperationException("FIRST"), new IOException("SECOND"));
        var aggregateSummary = SchedulerFailureDetails.Summary(aggregate);
        if (!aggregateSummary.Contains("FIRST") || !aggregateSummary.Contains("SECOND"))
            throw new InvalidOperationException("Aggregate exception test failed.");
        Console.WriteLine("PASS: nested and aggregate exceptions");
        TestWorkbook();
        Console.WriteLine("PASS: XLSX roundtrip");
        return 0;
    }
}
