using System.Data.Common;
using CreditScore.Engine;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace CreditScore.Infrastructure;

public sealed class ConfigurationDb(DbContextOptions<ConfigurationDb> options) : DbContext(options);

public sealed class SqlStore(string connectionString, ConfigurationDb db) : IStore
{
    private const string SnapshotSql = """
        SELECT s.org Org,s.config_version Version,s.config_hash Hash,s.payload Payload
        FROM cs.cs_config_snapshot s JOIN cs.cs_organization o ON o.organization_code=s.org
        WHERE s.org=@org AND s.config_version=COALESCE(@version,o.config_version)
        """;
    private const string SavedColumns = """
        org Org,request_id RequestId,input_hash InputHash,account_key AccountKey,masked_account MaskedAccount,
        config_version ConfigVersion,config_hash ConfigHash,evaluated_at EvaluatedAt,facts_cipher FactsCipher,result_json ResultJson
        """;
    private const string ChangeColumns =
        "change_id Id,org Org,maker Maker,base_version BaseVersion,state State,payload Payload,checker Checker,note Note";

    private static CommandDefinition Query(string sql, object parameters, CancellationToken ct, DbTransaction? tx = null)
        => new(sql, parameters, tx, cancellationToken: ct);

    public async Task<Snapshot?> Snapshot(string org, int? version, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        return await connection.QuerySingleOrDefaultAsync<Snapshot>(Query(SnapshotSql, new { org, version }, ct));
    }

    public async Task<Saved?> Find(string org, Guid id, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        return await connection.QuerySingleOrDefaultAsync<Saved>(Query(
            $"SELECT {SavedColumns} FROM cs.cs_evaluation WHERE org=@org AND request_id=@id", new { org, id }, ct));
    }

    public async Task<Saved[]> History(string org, string? accountKey, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        return (await connection.QueryAsync<Saved>(Query($"""
            SELECT TOP (100) {SavedColumns} FROM cs.cs_evaluation
            WHERE org=@org AND (@accountKey IS NULL OR account_key=@accountKey) ORDER BY evaluated_at DESC,request_id DESC
            """, new { org, accountKey }, ct))).ToArray();
    }

    public async Task<Saved> Save(Saved row, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
        try
        {
            await connection.ExecuteAsync(Query("""
                INSERT INTO cs.cs_evaluation
                (org,request_id,input_hash,account_key,masked_account,config_version,config_hash,evaluated_at,facts_cipher,result_json)
                VALUES (@Org,@RequestId,@InputHash,@AccountKey,@MaskedAccount,@ConfigVersion,@ConfigHash,@EvaluatedAt,@FactsCipher,@ResultJson)
                """, row, ct, tx));
            var result = Data.Read<Evaluation>(row.ResultJson);
            await InsertBreakdown(connection, tx, row, "cs_evaluation_gate",
                result.Gates.Select(g => (g.Code, Data.Write(g))), ct);
            await InsertBreakdown(connection, tx, row, "cs_evaluation_category",
                result.Categories.Select(c => (c.Code, Data.Write(c))), ct);
            await InsertBreakdown(connection, tx, row, "cs_evaluation_line",
                result.Categories.SelectMany(c => c.Parameters.Select(p => ($"{c.Code}/{p.Code}", Data.Write(p)))), ct);
            await connection.ExecuteAsync(Query("""
                INSERT cs.cs_evaluation_fact (org,request_id,code,cipher) VALUES (@Org,@RequestId,'__input_facts',@FactsCipher)
                """, row, ct, tx));
            await tx.CommitAsync(ct);
            return row;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            await tx.RollbackAsync(ct);
            return await Find(row.Org, row.RequestId, ct) ?? throw new InvalidOperationException("Duplicate result missing", ex);
        }
    }

    private static async Task InsertBreakdown(SqlConnection connection, SqlTransaction tx, Saved row,
        string table, IEnumerable<(string Code, string Json)> entries, CancellationToken ct)
    {
        foreach (var entry in entries)
            await connection.ExecuteAsync(Query(
                $"INSERT cs.{table} (org,request_id,code,payload) VALUES (@Org,@RequestId,@Code,@Json)",
                new { row.Org, row.RequestId, entry.Code, entry.Json }, ct, tx));
    }

    public async Task<Change[]> Changes(string org, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        return (await connection.QueryAsync<Change>(Query(
            $"SELECT {ChangeColumns} FROM cs.cs_config_change WHERE org=@org ORDER BY sequence DESC", new { org }, ct))).ToArray();
    }

    public async Task<Audit[]> Audits(string org, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        return (await connection.QueryAsync<Audit>(Query("""
            SELECT change_id ChangeId,actor Actor,action Action,occurred_at At,config_version Version,
            before_hash BeforeHash,after_hash AfterHash,note Note,before_json BeforeJson,after_json AfterJson
            FROM cs.cs_config_audit WHERE org=@org ORDER BY audit_id DESC
            """, new { org }, ct))).ToArray();
    }

    public async Task<Change> Mutate(string org, Guid id, string actor, string action, string? payload,
        string? note, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var connection = db.Database.GetDbConnection();
        var tx = transaction.GetDbTransaction();
        var current = await connection.ExecuteScalarAsync<int?>(Query("""
            SELECT config_version FROM cs.cs_organization WITH (UPDLOCK,HOLDLOCK) WHERE organization_code=@org
            """, new { org }, ct, tx));
        if (current is null) throw new ResourceException("Unknown organization");
        var live = await connection.QuerySingleAsync<Snapshot>(Query(SnapshotSql, new { org, version = current }, ct, tx));
        var existing = await connection.QuerySingleOrDefaultAsync<Change>(Query(
            $"SELECT {ChangeColumns} FROM cs.cs_config_change WHERE org=@org AND change_id=@id", new { org, id }, ct, tx));
        var open = await connection.ExecuteScalarAsync<int>(Query("""
            SELECT COUNT(*) FROM cs.cs_config_change WHERE org=@org AND is_open=1
            """, new { org }, ct, tx));
        var (change, publish, entry) = Workflow.Apply(org, id, actor, action, payload, note, live, existing, open != 0);
        var isOpen = change.State is "DRAFT" or "PENDING_APPROVAL";
        if (existing is null)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT cs.cs_config_change (org,change_id,maker,base_version,state,payload,is_open)
                VALUES ({org},{id},{actor},{change.BaseVersion},{change.State},{change.Payload},{isOpen})
                """, ct);
        else
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE cs.cs_config_change SET state={change.State},payload={change.Payload},checker={change.Checker},
                note={change.Note},is_open={isOpen} WHERE org={org} AND change_id={id}
                """, ct);
        if (publish is not null)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT cs.cs_config_snapshot (org,config_version,config_hash,payload)
                VALUES ({org},{publish.Version},{publish.Hash},{publish.Payload})
                """, ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE cs.cs_organization SET config_version={publish.Version} WHERE organization_code={org}
                """, ct);
            await ProjectRules(org, publish.Card(), ct);
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT cs.cs_config_audit (org,change_id,actor,action,occurred_at,config_version,before_hash,after_hash,note,before_json,after_json)
            VALUES ({org},{id},{actor},{action},{entry.At},{entry.Version},{entry.BeforeHash},{entry.AfterHash},{note},{entry.BeforeJson},{entry.AfterJson})
            """, ct);
        await transaction.CommitAsync(ct);
        return change;
    }

    private async Task ProjectRules(string org, Scorecard card, CancellationToken ct)
    {
        await Write("cs_org_constant", "ELIG_MIN_AMOUNT", card.MinAmount);
        await Write("cs_org_constant", "ELIG_MAX_AMOUNT", card.MaxAmount);
        await Write("cs_org_constant", "ELIG_STEP", card.Step);
        foreach (var item in card.Facts)
        {
            await Write("cs_fact_definition", item.Code, item);
            if (item.Source is null && item.Expression is null) await Write("cs_request_field", item.Code, item);
            if (item.Source is not null) await Write("cs_fact_source_binding", item.Code, item);
        }
        foreach (var source in card.Sources)
        {
            await Write("cs_source_api", source.Code, source);
            foreach (var input in source.Inputs) await Write("cs_source_api_param", $"{source.Code}/{input.Key}", input);
        }
        foreach (var gate in card.Gates) await Write("cs_gate", gate.Code, gate);
        foreach (var grade in card.Grades) await Write("cs_grade", grade.Code, grade);
        foreach (var category in card.Categories)
        {
            await Write("cs_category", category.Code, category);
            foreach (var rule in category.Rules) await Write("cs_category_rule", $"{category.Code}/{rule.Below}", rule);
            foreach (var parameter in category.Parameters)
            {
                var key = $"{category.Code}/{parameter.Code}";
                await Write("cs_parameter", key, parameter);
                foreach (var band in parameter.Bands) await Write("cs_band", $"{key}/{band.Code}", band);
                if (parameter.Evaluator == "ENUM")
                    foreach (var value in parameter.Values ?? []) await Write("cs_fact_enum_value", $"{key}/{value}", value);
            }
        }

        async Task Write<T>(string table, string key, T value)
        {
            var json = Data.Write(new { value });
#pragma warning disable EF1002 // Table names originate from fixed projection calls.
            await db.Database.ExecuteSqlRawAsync(
                $"INSERT cs.{table} (org,config_version,code,payload) SELECT organization_code,config_version,{{1}},{{2}} FROM cs.cs_organization WHERE organization_code={{0}}",
                new object[] { org, key, json }, ct);
#pragma warning restore EF1002
        }
    }
}
