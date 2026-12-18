using DMS.Integration.Mes.Database;
using System.Data;
using System.Globalization;
using System.Text;

namespace DMS.Integration.Mes.Reporting;

/// <summary>Read-only MESORD metrics based on the verified FASTEC availability classification.</summary>
public sealed class MesOrderTimeSummaryService
{
    private readonly MesDatabaseConnectionSettings _settings;
    private readonly string _schema;

    public MesOrderTimeSummaryService(MesDatabaseConnectionSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _settings.Normalize();
        _schema = MesConnectionHealthService.ValidateIdentifier(_settings.ReportingSchema);
    }

    internal readonly record struct Interval(DateTime Start, DateTime End);
    internal sealed record State(string MesId, string Workcenter, string Operation, Interval Time,
        int? Availability, string Name, bool Replacement);
    internal sealed record Person(string MesId, string Workcenter, string Operation, string Code, Interval Time);

    public sealed record Totals(double? ProductionHours, double? DowntimeHours,
        double? PersonHours, bool IncompleteAvailability);

    public sealed class Snapshot
    {
        private readonly IReadOnlyList<State> _states;
        private readonly IReadOnlyList<Person> _people;

        internal Snapshot(IReadOnlyList<State> states, IReadOnlyList<Person> people)
        {
            _states = states;
            _people = people;
        }

        public IReadOnlyList<string> StateNames => _states.Select(s => s.Name)
            .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.CurrentCultureIgnoreCase).ToArray();

        public Totals Calculate(string? operationCode = null, string? workcenter = null,
            MesOrderTimeSummarySettings? rules = null)
        {
            rules = (rules ?? new MesOrderTimeSummarySettings()).Validated();
            bool Fits(string op, string wc) => string.IsNullOrEmpty(operationCode) ||
                (string.Equals(op, operationCode, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(wc, workcenter, StringComparison.OrdinalIgnoreCase));

            var states = _states.Where(s => Fits(s.Operation, s.Workcenter) && !s.Replacement).ToList();
            var people = _people.Where(p => Fits(p.Operation, p.Workcenter)).ToList();

            bool Production(State s) => s.Availability is int code && rules.ProductionAvailabilityCodes.Contains(code);
            bool Failure(State s) => s.Availability is int code && rules.DowntimeAvailabilityCodes.Contains(code);
            double MachineHours(Func<State, bool> predicate) => states
                .Where(predicate)
                .GroupBy(s => s.Workcenter, StringComparer.OrdinalIgnoreCase)
                .Sum(g => Merge(g.Select(s => s.Time)).Sum(i => (i.End - i.Start).TotalHours));

            // Unassigned *known* groups are deliberately omitted, not an error.
            bool incomplete = states.Any(s => s.Availability is not (1 or 2 or 3));
            foreach (var group in states.GroupBy(s => s.Workcenter, StringComparer.OrdinalIgnoreCase))
            {
                var prod = Merge(group.Where(Production).Select(s => s.Time));
                var down = Merge(group.Where(Failure).Select(s => s.Time));
                if (prod.Any(a => down.Any(b => a.Start < b.End && a.End > b.Start)))
                    incomplete = true;
            }

            // Personnel intervals are already clipped to the exact order and MES fact.
            // Exclude only the configured state names on that same workcenter. Never
            // restrict personnel to productive availability or infer exclusions from IsSetup.
            // Include the other operation facts of the same order on that workcenter,
            // so overlapping state vectors cannot conceal a configured exclusion.
            var excludedNames = new HashSet<string>(rules.ExcludedPersonStateNames, StringComparer.OrdinalIgnoreCase);
            var excludedByWorkcenter = _states.Where(s => excludedNames.Contains(s.Name.Trim()))
                .GroupBy(s => s.Workcenter, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => Merge(g.Select(s => s.Time)), StringComparer.OrdinalIgnoreCase);
            var knownByWorkcenter = _states.Where(s => !string.IsNullOrWhiteSpace(s.Name))
                .GroupBy(s => s.Workcenter, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => Merge(g.Select(s => s.Time)), StringComparer.OrdinalIgnoreCase);

            // State gaps do not discard valid logins, but their exclusions cannot be verified.
            if (excludedNames.Count > 0 && people.Any(p =>
                !knownByWorkcenter.TryGetValue(p.Workcenter, out var coverage) ||
                Subtract(new List<Interval> { p.Time }, coverage).Count > 0))
                incomplete = true;

            var personHours = people.GroupBy(p => p.Code, StringComparer.OrdinalIgnoreCase)
                .Sum(g => Merge(g.SelectMany(p =>
                    excludedByWorkcenter.TryGetValue(p.Workcenter, out var excluded)
                        ? Subtract(new List<Interval> { p.Time }, excluded)
                        : new List<Interval> { p.Time }))
                    .Sum(i => (i.End - i.Start).TotalHours));

            bool hasKnown = states.Any(s => s.Availability is 1 or 2 or 3);
            // No personnel records remains unavailable rather than a fabricated zero.
            return new Totals(hasKnown ? MachineHours(Production) : null,
                hasKnown ? MachineHours(Failure) : null,
                people.Count > 0 ? personHours : null, incomplete);
        }
    }

    private static Interval Intersect(Interval a, Interval b) =>
        new(a.Start > b.Start ? a.Start : b.Start, a.End < b.End ? a.End : b.End);

    private static List<Interval> Merge(IEnumerable<Interval> intervals)
    {
        var result = new List<Interval>();
        foreach (var next in intervals.Where(x => x.End > x.Start)
            .OrderBy(x => x.Start).ThenBy(x => x.End))
        {
            if (result.Count == 0 || next.Start > result[^1].End)
                result.Add(next);
            else if (next.End > result[^1].End)
                result[^1] = new Interval(result[^1].Start, next.End);
        }
        return result;
    }

    private static List<Interval> Subtract(List<Interval> source, List<Interval> excluded)
    {
        var result = new List<Interval>();
        foreach (var item in source)
        {
            var start = item.Start;
            foreach (var block in excluded)
            {
                if (block.End <= start) continue;
                if (block.Start >= item.End) break;
                if (block.Start > start) result.Add(new Interval(start, block.Start));
                if (block.End > start) start = block.End;
                if (start >= item.End) break;
            }
            if (start < item.End) result.Add(new Interval(start, item.End));
        }
        return result;
    }

    private static string Normalize(string value) =>
        new string(value.Normalize(NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            .ToArray()).Trim().ToLowerInvariant();

    private static bool IsReplacement(params string[] values) => values.Any(v =>
    {
        var text = Normalize(v);
        return text.Contains("nahradni stroj", StringComparison.Ordinal) ||
               text.Contains("replacement machine", StringComparison.Ordinal) ||
               text.Contains("ersatzmaschine", StringComparison.Ordinal);
    });

    public async Task<Snapshot> ReadAsync(string orderCode, DateTime from, DateTime to,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(orderCode))
            throw new ArgumentException("MESORD requires an exact order code.", nameof(orderCode));
        to = to > DateTime.Now ? DateTime.Now : to;
        if (to <= from) return new Snapshot(Array.Empty<State>(), Array.Empty<Person>());

        await using var connection = await new MesSqlConnectionFactory()
            .OpenAsync(_settings, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = _settings.CommandTimeoutSeconds;

        // Same raw state vector and mapping used by MesPlachtaReportService.
        // Personnel are read as individual FactHResLinkExt intervals: unlike
        // MES06's grouped login report, this preserves logout/re-login gaps.
        command.CommandText = $"""
            SELECT mes.ID, wc.Code, op.OperationCode, v.starttime, v.endtime,
                   mes.Starttime, mes.Endtime, v.availability, v.state_name,
                   stateDef.IsSetup, stateDef.Description, stateDef.CategoryName
            FROM dbo.machine_state_vector v
            INNER JOIN [{_schema}].[FactMdaMes] mes ON mes.ID = v.mes_id
            INNER JOIN [{_schema}].[DimWorkcenter] wc ON wc.ID = mes.WorkcenterID
            INNER JOIN [{_schema}].[DimMdaOperation] op ON op.ID = mes.OperationID
            OUTER APPLY (
                SELECT TOP (1) sd.IsSetup, sd.Description, sd.CategoryName
                FROM [{_schema}].[DimMdaState] sd
                WHERE sd.WorkcenterID = mes.WorkcenterID AND sd.Name = v.state_name
                ORDER BY CASE WHEN sd.IsActive = 1 THEN 0 ELSE 1 END, sd.ID DESC
            ) stateDef
            WHERE op.OrderCode = @order AND v.starttime < @to
              AND COALESCE(v.endtime, @to) > @from
              AND mes.Starttime < @to AND COALESCE(mes.Endtime, @to) > @from;

            SELECT DISTINCT mes.ID, wc.Code, op.OperationCode, h.HumanCode,
                   h.Starttime, h.Endtime, mes.Starttime, mes.Endtime
            FROM [{_schema}].[FactHResLinkExt] h
            INNER JOIN [{_schema}].[FactMdaMes] mes ON mes.ID = h.MesID
            INNER JOIN [{_schema}].[DimWorkcenter] wc ON wc.ID = mes.WorkcenterID
            INNER JOIN [{_schema}].[DimMdaOperation] op ON op.ID = mes.OperationID
            WHERE op.OrderCode = @order AND h.Starttime < @to
              AND COALESCE(h.Endtime, @to) > @from
              AND mes.Starttime < @to AND COALESCE(mes.Endtime, @to) > @from
              AND NULLIF(LTRIM(RTRIM(h.HumanCode)), '') IS NOT NULL;
            """;
        command.Parameters.Add("@order", SqlDbType.NVarChar, 255).Value = orderCode.Trim();
        command.Parameters.Add("@from", SqlDbType.DateTime2).Value = from;
        command.Parameters.Add("@to", SqlDbType.DateTime2).Value = to;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        string Text(int i) => reader.IsDBNull(i) ? "" :
            Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)?.Trim() ?? "";
        DateTime Date(int i) => reader.GetDateTime(i);
        DateTime End(int i) => reader.IsDBNull(i) ? to : Date(i);
        Interval Clip(int start, int end, int mesStart, int mesEnd) =>
            Intersect(Intersect(new Interval(Date(start), End(end)),
                new Interval(Date(mesStart), End(mesEnd))), new Interval(from, to));

        var states = new List<State>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.IsDBNull(3) || reader.IsDBNull(5)) continue;
            var time = Clip(3, 4, 5, 6);
            if (time.End <= time.Start) continue;
            int? availability = reader.IsDBNull(7) ? null : Convert.ToInt32(reader.GetValue(7));
            bool replacement = IsReplacement(Text(8), Text(10), Text(11));
            states.Add(new State(Text(0), Text(1), Text(2), time, availability, Text(8), replacement));
        }

        if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("MESORD personnel result set is missing.");
        var people = new List<Person>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.IsDBNull(4) || reader.IsDBNull(6)) continue;
            var time = Clip(4, 5, 6, 7);
            var code = Text(3);
            if (time.End > time.Start && code.Length > 0)
                people.Add(new Person(Text(0), Text(1), Text(2), code, time));
        }

        return new Snapshot(states, people);
    }
}
