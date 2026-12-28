using System.Text.Json;
using Meridian.Ui.Shared.Services.InvestmentReview;
using Npgsql;
using static Meridian.Ui.Shared.Services.InvestmentReview.Review;

// Only used by postgres.sh with the private socket it creates. No application connection settings.
internal sealed class PostgresBench(NpgsqlConnection db, DateOnly day, DateTimeOffset known) : IReviewSource
{
    private int queries;
    private bool delay;
    private static ReviewScope Scope(string account, string family, int id) =>
        new("synthetic", "company", "entity", account, "revision", id.ToString(), "USD", family);

    public static void Run(string[] args, DateOnly day, DateTimeOffset known, Preferred[] series, Bullet[] lots,
        Mortgage[] loans, Interest[] interests, Inventory[] pools, Action<string, Action> measure)
    {
        var seed = args[1] == "seed";
        using var db = new NpgsqlConnection(new NpgsqlConnectionStringBuilder
        {
            Host = args[0],
            Database = "postgres",
            Username = seed ? "postgres" : "wave_reader",
            Pooling = false,
            Multiplexing = false,
            CommandTimeout = 120
        }.ConnectionString);
        db.Open();
        var bench = new PostgresBench(db, day, known);
        if (seed)
        {
            using var copy = db.BeginBinaryImport("COPY review_input FROM STDIN (FORMAT BINARY)");
            void Insert(string family, int index, object input, int revision = 1, string account = "a")
            {
                copy.StartRow();
                copy.Write(account);
                copy.Write(family);
                copy.Write(index);
                copy.Write(revision);
                copy.Write(known.AddHours(revision - 1));
                copy.Write(JsonSerializer.Serialize(input));
            }
            for (var i = 0; i < series.Length; i++)
            {
                Insert("E", i, series[i] with { History = series[1].History });
                if (i % 100 == 0)
                    Insert("E", i, series[i], 2);
            }
            for (var i = 0; i < lots.Length; i++)
            {
                Insert("F", i, lots[i] with { BasisReduction = 0 });
                if (i % 100 == 0)
                    Insert("F", i, lots[i], 2);
            }
            for (var i = 0; i < loans.Length; i++)
                Insert("G", i, loans[i]);
            for (var i = 0; i < interests.Length; i++)
                Insert("H", i, interests[i] with { Notices = interests[1].Notices });
            Insert("H", 0, interests[0], 2);
            for (var i = 0; i < pools.Length; i++)
                Insert("K", i, pools[i] with { Claims = pools[1].Claims });
            Insert("K", 0, pools[0], 2);
            Insert("E", 0, series[1], 1, "b");
            Require(copy.Complete() == 68113);
            return;
        }
        using var check = new NpgsqlCommand("SELECT current_setting('transaction_read_only')", db);
        Require((string?)check.ExecuteScalar() == "on");
        var later = known.AddHours(1);
        var sizes = new Dictionary<string, int> { ["E"] = 1000, ["F"] = 10000, ["G"] = 2000, ["H"] = 5000, ["K"] = 50000 };
        var balloons = loans.Select(x =>
        {
            var report = new Review();
            x.Project(report, day, default);
            return Value(report.Lines, "Contract balloon");
        }).ToArray();
        void Time(string name, int expectedCalls, Action action)
        {
            measure($"{name}/q{expectedCalls}", () =>
            {
                bench.queries = 0;
                action();
                Require(bench.queries == expectedCalls);
            });
        }
        foreach (var (family, size) in sizes)
        {
            Time(family, size / 1000, () =>
            {
                for (int first = 0; first < size; first += 1000)
                {
                    int index = first;
                    foreach (var item in bench.Fetch("a", family, first, 1000, later))
                    {
                        Require(item.Scope == Scope("a", family, index));
                        var lines = Calculate(item, default, later).Lines;
                        switch (family)
                        {
                            case "E":
                                Require(Value(lines, "Issuer outstanding at current size") == 300000 &&
                                    Value(lines, "Issuer accumulation at current size") == (index % 100 == 0 ? 296250 : 300000));
                                break;
                            case "F":
                                Require(Value(lines, "Closing cost") - Value(lines, "Disposed basis") == (index % 100 == 0 ? 999 : 1000)
                                    && Value(lines, "Cost unexplained") == (index % 100 == 0 ? .75m : 0));
                                break;
                            case "G":
                                Require(Value(lines, "Regular principal total") + Value(lines, "Contract balloon") == 120000 &&
                                    Value(lines, "Contract balloon") == balloons[index]);
                                break;
                            case "H":
                                Require(Value(lines, "Uncalled") == (index == 0 ? 901 : 900));
                                break;
                            case "K":
                                Require(Value(lines, "sale free") == (index == 0 ? 5001 : 5000));
                                break;
                        }
                        index++;
                    }
                    Require(index == first + 1000);
                }
            });
        }
        foreach (var family in new[] { "F", "H" })
        {
            var key = family == "F" ? "Cost unexplained" : "Uncalled";
            var checkpoint = Enumerable.Range(0, sizes[family] / 1000)
                .SelectMany(i => bench.Fetch("a", family, i * 1000, 1000, known))
                .Select(x => Value(Calculate(x, default).Lines, key)).ToArray();
            Require(checkpoint.Length == sizes[family]);
            Time(family + "-incremental", 1, () =>
            {
                var values = checkpoint.ToArray();
                var changed = 0;
                foreach (var item in bench.Fetch("a", family, 0, values.Length, later, true))
                {
                    values[int.Parse(item.Scope.Population)] = Value(Calculate(item, default).Lines, key);
                    changed++;
                }
                Require(changed == (family == "F" ? 100 : 1));
                for (int i = 0; i < values.Length; i++)
                    Require(values[i] == (family == "F" ? i % 100 == 0 ? .75m : 0 : i == 0 ? 901 : 900));
            });
        }
        Time("G-stream", 2, () =>
        {
            for (int i = 0; i < 2; i++)
            {
                foreach (var row in bench.Fetch("a", "G", i * 1000, 1000, later))
                {
                    var payments = row.Facts.Deserialize<Mortgage>()!.Schedule(default);
                    decimal principal = 0, balloon = 0;
                    foreach (var p in payments)
                    {
                        principal += p.Principal;
                        balloon += p.Balloon;
                    }
                    Require(principal + balloon == 120000 && balloons[int.Parse(row.Scope.Population)] == balloon);
                }
            }
        });
        var scopes = sizes.Keys.Select(x => Scope("a", x, 0)).Append(Scope("b", "E", 0)).ToArray();
        var reader = new ReviewReader(scopes.Select(x => new ReviewGrant("operator", x, x.Population)), bench);
        ReviewResult Read(ReviewScope scope, DateTimeOffset cutoff) =>
            reader.ReadAsync("operator", scope, day, cutoff, default).GetAwaiter().GetResult()!;
        Time("E-drill", 2, () => Require(Value(Read(scopes[0], later).Lines, "Issuer accumulation at current size") == 296250));
        var blocked = Enumerable.Range(0, 2000).Union(Enumerable.Range(2500, 3000)).Count();
        Time("K-release", 4, () =>
        {
            Require(Value(Read(scopes[4], known).Lines, "sale free") == 10000 - blocked);
            Require(Value(Read(scopes[4], later).Lines, "sale free") == 10001 - blocked);
        });
        var isolated = scopes.Select(s => Read(s, known).Lines).ToArray();
        foreach (var size in new[] { 25, 100 })
        {
            Time("F-page-" + size, 1, () => Require(bench.Fetch("a", "F", 0, size, later).Count() == size));
            Time("H-page-" + size, 1, () =>
            {
                using var cmd = new NpgsqlCommand("SELECT population,due,notice FROM upcoming ORDER BY due,population,notice LIMIT $1", db);
                cmd.Parameters.AddWithValue(size);
                bench.queries++;
                using var rows = cmd.ExecuteReader();
                int i = 0;
                while (rows.Read())
                    Require(rows.GetInt32(0) == ++i && rows.GetFieldValue<DateOnly>(1) == day && rows.GetString(2) == "0");
                Require(i == size);
            });
            Time("Cancel-" + size, 1, () =>
            {
                using var stop = new CancellationTokenSource();
                bench.delay = true;
                var slow = reader.ReadAsync("operator", scopes[0], day, known, stop.Token);
                stop.CancelAfter(10);
                try
                {
                    slow.GetAwaiter().GetResult();
                    throw new InvalidOperationException("Cancellation ignored");
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    bench.delay = false;
                }
            });
            Time("Mixed-" + size, 24, () =>
            {
                int count = 0;
                for (int i = 0; i < 5; i++)
                {
                    var report = Read(scopes[i], known);
                    var drill = Read(scopes[i], known);
                    Require(report.Lines.SequenceEqual(isolated[i]) && report.Lines.SequenceEqual(drill.Lines));
                    count += report.Lines.Take(i == 0 ? size - 20 : 5).Count();
                }
                Require(count == size && Read(scopes[5], known).Lines.SequenceEqual(isolated[5]));
                Require(Value(Read(scopes[1], later).Lines, "Cost unexplained") == .75m);
            });
        }
    }

    private static decimal Value(List<ReviewLine> lines, string label) => decimal.Parse(lines.Single(x => x.Label == label).Value);

    private IEnumerable<ReviewSnapshot> Fetch(string account, string family, int first, int count, DateTimeOffset cutoff, bool changes = false)
    {
        using var cmd = new NpgsqlCommand("""
            SELECT DISTINCT ON (population) population,revision,known,payload FROM review_input
            WHERE account=$1 AND family=$2 AND population >= $3 AND population < $4 AND known <= $5
              AND (NOT $6 OR revision>1)
            ORDER BY population,revision DESC LIMIT 1000
            """, db);
        foreach (object value in new object[] { account, family, first, first + count, cutoff, changes })
            cmd.Parameters.AddWithValue(value);
        queries++;
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
            yield return new(Scope(account, family, rows.GetInt32(0)), day, rows.GetFieldValue<DateTimeOffset>(2), "fixture",
                rows.GetInt32(1), rows.GetInt32(1) == 1 ? null : 1, "reviewed", JsonSerializer.Deserialize<JsonElement>(rows.GetString(3)));
    }

    public async Task<ReviewResult> ReadAsync(ReviewGrant grant, DateOnly date, DateTimeOffset cutoff, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Require(date == day && cutoff >= known);
        if (delay)
        {
            using var command = new NpgsqlCommand("SELECT pg_sleep(30)", db);
            queries++;
            await command.ExecuteScalarAsync(ct);
        }
        var scope = grant.Scope;
        var row = Fetch(scope.Account, scope.Family, int.Parse(scope.Population), 1, cutoff).Single();
        Require(row.Scope == scope);
        return new ReviewResult(row, cutoff, Calculate(row, ct, cutoff).Lines);
    }
}
