using System.Text.Json;
using CreditScore.Engine;
using CreditScore.Infrastructure;

var date = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
var payload = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "JBPLC.json"));
var card = Data.Read<Scorecard>(payload);
Validation.Check(card);

var supplied = new Dictionary<string, JsonElement>
{
    ["aggregate_emi_of_other_bank"] = Literal(30000),
    ["aggregate_card_limit_of_other_bank"] = Literal(500000)
};
var loader = new FactLoader(new DevelopmentSources());
var facts = await loader.Load("JBPLC", card, "0345512008", supplied, default);
var example = Scoring.Evaluate(card, facts, date);
Check("Workbook cap example", example is { EligibleAmount: 20000, Score: 72, Grade: "B",
    LimitDriver: "CATEGORY_CAP:REPAYMENT_HISTORY", Trials.Count: 7 });

var missing = await loader.Load("JBPLC", card, "0000000001", supplied, default);
Check("Missing facts are explicit", Scoring.Evaluate(card, missing, date) is { Status: "INCOMPLETE", EligibleAmount: 0 } incomplete
    && incomplete.MissingFacts.Contains("salary") && incomplete.MissingFacts.Contains("employedSince"));
var timeout = await loader.Load("JBPLC", card, "0000000002", supplied, default);
Check("Timed-out facts produce no offer", Scoring.Evaluate(card, timeout, date).Status == "INCOMPLETE");
var (sourceOne, sourceTwo) = (new Source("FIRST", 2000, 0, "TREAT_AS_MISSING", new() { ["accountNo"] = "accountNo" }),
    new Source("SECOND", 2000, 0, "TREAT_AS_MISSING", new() { ["accountNo"] = "accountNo" }));
var sourceThree = new Source("THIRD", 2000, 0, "TREAT_AS_MISSING", new() { ["dependency"] = "first" });
var ordered = new OrderedSourceClient();
var schedule = card with
{
    Facts = [new("first", "NUMBER", Source: "FIRST", Path: "value")],
    Sources = [sourceOne, sourceTwo, sourceThree]
};
await new FactLoader(ordered).Load("JBPLC", schedule, "1", new Dictionary<string, JsonElement>(), default);
Check("Independent sources overlap and dependent sources wait", ordered.OrderCorrect);
var retryClient = new RetrySourceClient();
var retryCard = schedule with
{
    Sources = [sourceOne with { TimeoutMs = 25, Retries = 2, OnError = "FAIL_REQUEST" }]
};
await Throws<SourceUnavailableException>(async () =>
{
    _ = await new FactLoader(retryClient).Load("JBPLC", retryCard, "1", new Dictionary<string, JsonElement>(), default);
});
Check("Timeout retries follow configured policy", retryClient.Attempts == 3);

var baseline = new Scorecard(10000, 50000, 10000, 10, [], [], [],
    [new("CATEGORY", 10, [new("PARAMETER", "RANGE", "assessed_amount", 10,
        [new("PASS", null, 50000, null, 10), new("CAP", 50000, null, null, 3)])],
        [new(5, "CAP_LIMIT", 20000, "Cap applies only in the top band")])],
    [new("A", 0, 10, 50000, "AUTO_APPROVE")]);
Validation.Check(baseline);
var noFacts = new Dictionary<string, JsonElement>();
var boundary = Scoring.Evaluate(baseline, noFacts, date);
Check("Descending search preserves 40,000 even though 50,000 caps at 20,000",
    boundary.EligibleAmount == 40000 && boundary.Trials.Count == 2 && boundary.Categories[0].Parameters[0].Band == "PASS");
var atBoundary = Scoring.Evaluate(baseline with { MinAmount = 50000 }, noFacts, date);
Check("Exact band boundary belongs to next band", atBoundary.Categories[0].Parameters[0].Band == "CAP" && atBoundary.EligibleAmount == 0);
ThrowsSync<ConfigurationException>(() => Validation.Check(baseline with
{
    Categories = [baseline.Categories[0] with
    {
        Parameters = [baseline.Categories[0].Parameters[0] with
        {
            Bands = [new("PASS", null, 50001, null, 10), new("CAP", 50000, null, null, 3)]
        }]
    }]
}));
Check("Band overlaps rejected", true);
ThrowsSync<ConfigurationException>(() => Validation.Check(card with
{
    Facts = [.. card.Facts, new("cycle1", "NUMBER", Expression: new("FACT", Fact: "cycle2")),
        new("cycle2", "NUMBER", Expression: new("FACT", Fact: "cycle1"))]
}));
Check("Expression cycles rejected", true);
ThrowsSync<ConfigurationException>(() => Validation.Check(card with
{
    Sources = [.. card.Sources.Select(source => source.Code == "CBS"
        ? source with { Inputs = new() { ["salary"] = "salary" } } : source)]
}));
Check("Source cycles rejected", true);
var referral = await loader.Load("JBPLC", card, "0000000004", supplied, default);
Check("Referral cannot produce an offer", Scoring.Evaluate(card, referral, date) is { Status: "REFERRED", EligibleAmount: 0 });

static JsonElement Literal<T>(T value) => JsonSerializer.SerializeToElement(value);
static void Check(string name, bool success)
{
    if (!success) throw new Exception($"FAILED: {name}");
    Console.WriteLine($"PASS {name}");
}
static void ThrowsSync<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}
static async Task Throws<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

sealed class RetrySourceClient : ISourceClient
{
    public int Attempts { get; private set; }

    public async Task<JsonElement> Fetch(string org, Source source, IReadOnlyDictionary<string, object> inputs, CancellationToken ct)
    {
        Attempts++;
        await Task.Delay(Timeout.Infinite, ct);
        return default;
    }
}

sealed class OrderedSourceClient : ISourceClient
{
    private readonly TaskCompletionSource secondStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool OrderCorrect { get; private set; }

    public async Task<JsonElement> Fetch(string org, Source source, IReadOnlyDictionary<string, object> inputs, CancellationToken ct)
    {
        if (source.Code == "FIRST") await secondStarted.Task.WaitAsync(ct);
        if (source.Code == "SECOND") secondStarted.SetResult();
        if (source.Code == "THIRD") OrderCorrect = inputs.TryGetValue("dependency", out var value) && value is 10m;
        return JsonSerializer.SerializeToElement(new { value = 10 });
    }
}
