namespace DebugBundle.Sdk.Tests;

public sealed class SecurityTests
{
    [Fact]
    public void PrivateDecisions()
    {
        var client = global::DebugBundle.DebugBundle.Security(new string('2', 64), 1, "acme");
        Assert.Contains("framework.decision", client.FrameworkDecision("access_denied"));
        Assert.Null(client.FrameworkDecision("other"));
        var body = client.SignInFailed("opaque-7");
        Assert.Contains("384daec88bf9ab16f35e05ca7b50954529d67e194db4d0cf6458c12c045a0da5", body);
        Assert.DoesNotContain("opaque-7", body);
        Assert.DoesNotContain("account_ref", client.SignInFailed());
        Assert.Null(client.AccessDenied("actor", "other"));
        Assert.NotNull(client.AccessDenied("actor", "data_export"));
        Assert.NotNull(client.CredentialRevokedUse("id"));
        Assert.Null(client.SignInFailed("person@example.org"));

        var frameworkOnly = global::DebugBundle.DebugBundle.Security();
        Assert.Contains("framework.decision", frameworkOnly.FrameworkDecision("account_locked"));
        Assert.NotNull(frameworkOnly.SignInFailed());
        Assert.Null(frameworkOnly.SignInFailed("opaque-7"));
        Assert.Null(frameworkOnly.AccessDenied("actor", "data_export"));
        Assert.Null(global::DebugBundle.DebugBundle.Security(new string('2', 64), 65536, "acme").FrameworkDecision("account_locked"));
    }
}
