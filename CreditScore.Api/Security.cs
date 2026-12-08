using System.Security.Claims;
using System.Text.Encodings.Web;
using CreditScore.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

public sealed class DevelopmentAuth(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var identity = Request.Headers.Authorization.ToString() switch
        {
            "Bearer dev-operator" => ("operator", "Operator", "JBPLC"),
            "Bearer dev-demo" => ("demo", "Operator", "PADMA"),
            "Bearer dev-designer" => ("maker", "Designer", "JBPLC"),
            "Bearer dev-approver" => ("checker", "Approver", "JBPLC"),
            "Bearer dev-auditor" => ("auditor", "Auditor", "JBPLC"),
            "Bearer dev-maker-dual" => ("maker", "Designer,Approver", "JBPLC"),
            _ => default
        };
        if (identity.Item1 is null) return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new List<Claim> { new("sub", identity.Item1), new("organization", identity.Item3) };
        claims.AddRange(identity.Item2.Split(',').Select(role => new Claim("role", role)));
        return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(
            new ClaimsIdentity(claims, Scheme.Name, "sub", "role")), Scheme.Name)));
    }
}

public sealed class MountedCredentialVault(IConfiguration configuration) : ICredentialVault
{
    public async Task<string> Resolve(string org, string source, string reference, CancellationToken ct)
    {
        var mount = configuration.GetSection("Vault:Mounts").GetChildren()
            .SingleOrDefault(item => item["Organization"] == org && item["Source"] == source && item["Reference"] == reference);
        if (mount?["Path"] is not { } path || !Path.IsPathFullyQualified(path))
            throw new SourceUnavailableException("Vault reference unavailable");
        try
        {
            var credential = (await File.ReadAllTextAsync(path, ct)).Trim();
            if (credential.Length == 0) throw new SourceUnavailableException("Vault credential unavailable");
            return credential;
        }
        catch (IOException) { throw new SourceUnavailableException("Vault credential unavailable"); }
        catch (UnauthorizedAccessException) { throw new SourceUnavailableException("Vault credential unavailable"); }
    }
}
