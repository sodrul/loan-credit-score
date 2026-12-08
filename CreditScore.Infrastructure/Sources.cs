using System.Net.Http.Json;
using System.Text.Json;
using CreditScore.Engine;

namespace CreditScore.Infrastructure;

public interface ISourceClient
{
    Task<JsonElement> Fetch(string org, Source source, IReadOnlyDictionary<string, object> inputs, CancellationToken ct);
}
public sealed class SourceUnavailableException(string code) : Exception(code);
public sealed class FactLoader(ISourceClient client)
{
    public async Task<Dictionary<string, JsonElement>> Load(string org, Scorecard card, string account,
        IReadOnlyDictionary<string, JsonElement> supplied, CancellationToken ct)
    {
        var definitions = card.Facts.ToDictionary(f => f.Code);
        var sources = card.Sources.ToDictionary(s => s.Code);
        var calls = new Dictionary<string, Task<JsonElement?>>();

        Task<JsonElement?> Resolve(string code)
        {
            if (calls.TryGetValue(code, out var call)) return call;
            var source = sources[code];
            var dependencies = source.Inputs.Values.Where(key => key != "accountNo")
                .Select(key => definitions[key].Source).OfType<string>().Distinct()
                .ToDictionary(key => key, Resolve);
            call = Fetch(source, dependencies);
            calls.Add(code, call);
            return call;
        }

        JsonElement? Value(Fact fact, JsonElement? response)
        {
            if (fact.Source is null)
                return supplied.TryGetValue(fact.Code, out var input) ? input : fact.Default;
            var value = response;
            foreach (var segment in (fact.Path ?? fact.Code).Split('.'))
                value = value is { ValueKind: JsonValueKind.Object } element && element.TryGetProperty(segment, out var child)
                    ? child : null;
            return value is { ValueKind: not JsonValueKind.Null } ? value : fact.Default;
        }

        async Task<JsonElement?> Fetch(Source source, Dictionary<string, Task<JsonElement?>> dependencies)
        {
            await Task.WhenAll(dependencies.Values);
            var parameters = new Dictionary<string, object>();
            foreach (var (name, key) in source.Inputs)
            {
                if (key == "accountNo") { parameters.Add(name, account); continue; }
                var definition = definitions[key];
                var response = definition.Source is { } parent ? await dependencies[parent] : null;
                if (Value(definition, response) is not { ValueKind: not JsonValueKind.Null } value) return null;
                try { parameters.Add(name, Expressions.Typed(definition.Type, value)); }
                catch (Exception ex) when (ex is ConfigurationException or FormatException) { return null; }
            }
            for (var attempt = 0; attempt <= source.Retries; attempt++)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(source.TimeoutMs);
                try { return await client.Fetch(org, source, parameters, timeout.Token).WaitAsync(timeout.Token); }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    ex is OperationCanceledException or HttpRequestException or JsonException or SourceUnavailableException) { }
            }
            return source.OnError == "FAIL_REQUEST" ? throw new SourceUnavailableException(source.Code) : null;
        }

        await Task.WhenAll(sources.Keys.Select(Resolve).ToArray());
        var values = new Dictionary<string, JsonElement>();
        foreach (var fact in card.Facts.Where(f => f.Expression is null))
        {
            var response = fact.Source is { } source ? await calls[source] : null;
            if (Value(fact, response) is { ValueKind: not JsonValueKind.Null } value)
            {
                try { values.Add(fact.Code, JsonSerializer.SerializeToElement(Expressions.Typed(fact.Type, value))); }
                catch (Exception ex) when (ex is ConfigurationException or FormatException) { }
            }
        }
        return values;
    }
}

public sealed class DevelopmentSources : ISourceClient
{
    public async Task<JsonElement> Fetch(string org, Source source, IReadOnlyDictionary<string, object> inputs, CancellationToken ct)
    {
        var account = inputs.GetValueOrDefault("accountNo") as string;
        if (source.Code == "HRIS" && inputs.GetValueOrDefault("customerId") is string customerId)
            account = customerId.Split(':', 2).Last();
        if (account == "0000000002" && source.Code == "HRIS") await Task.Delay(Timeout.Infinite, ct);
        if (account == "0000000001" && source.Code == "HRIS") return JsonSerializer.SerializeToElement(new { });
        object payload = source.Code switch
        {
            "CBS" => new { kyc = account != "0000000003", adverse = account == "0000000004",
                history = "MODERATE", customerId = $"synthetic-customer:{account}", opened = "2016-01-01" },
            "HRIS" => new { salary = 145000, employedSince = "2013-05-01", employment = "PERMANENT" },
            "BANK_STATEMENT" => new { averageBalance = 100000 },
            _ => throw new SourceUnavailableException(source.Code)
        };
        return JsonSerializer.SerializeToElement(payload);
    }
}

public interface ICredentialVault
{
    Task<string> Resolve(string org, string source, string reference, CancellationToken ct);
}

public sealed class HttpSourceClient(HttpClient http, ICredentialVault vault, Func<string, string, Uri?> endpoint) : ISourceClient
{
    public async Task<JsonElement> Fetch(string org, Source source, IReadOnlyDictionary<string, object> inputs, CancellationToken ct)
    {
        var uri = endpoint(org, source.Code);
        if (uri is null || uri.Scheme != Uri.UriSchemeHttps) throw new SourceUnavailableException(source.Code);
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(inputs) };
        if (source.CredentialRef is { } reference)
            request.Headers.Authorization = new("Bearer", await vault.Resolve(org, source.Code, reference, ct));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
    }
}
