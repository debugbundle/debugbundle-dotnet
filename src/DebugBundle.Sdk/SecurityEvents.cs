using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DebugBundle;

public static partial class DebugBundle
{
    public static SecurityEvents Security() => new();
    public static SecurityEvents Security(string key, int version, string tenant) => new(key, version, tenant);
}

/// <summary>Single-event request bodies for a trusted application queue.</summary>
public sealed class SecurityEvents
{
    private readonly byte[]? _key;
    private readonly int _version;
    private readonly string? _tenant;
    private readonly bool _ready;

    internal SecurityEvents()
    {
        _ready = true;
    }

    internal SecurityEvents(string key, int version, string tenant)
    {
        if (key is null || !Regex.IsMatch(key, @"\A[a-f0-9]{64}\z") || version is < 1 or > 65535 || !Valid(tenant)) return;
        _key = new byte[32];
        for (var i = 0; i < _key.Length; i++)
            _key[i] = Convert.ToByte(key.Substring(i * 2, 2), 16);
        _version = version;
        _tenant = tenant;
        _ready = true;
    }

    private static bool Valid(string? value) => value is not null && Regex.IsMatch(value, @"\A[A-Za-z0-9_.:-]{1,128}\z");

    public string? SignInFailed(string? accountRef = null) => Body("auth.sign_in_failed", "account", accountRef);

    public string? AccessDenied(string actorRef, string action) =>
        action is "data_export" or "role_change" or "api_key_create" ? Body("admin.action_denied", "actor", actorRef, action) : null;

    public string? FrameworkDecision(string action) =>
        action is "sign_in_failed" or "access_denied" or "account_locked" or "csrf_rejected"
            ? Body("framework.decision", "framework", null, action) : null;

    public string? CredentialRevokedUse(string credentialRef) => Body("auth.revoked_credential_presented", "credential", credentialRef);

    private string? Body(string name, string purpose, string? id, string? action = null)
    {
        if (!_ready || (!Valid(id) && !(id is null && (purpose == "account" || purpose == "framework"))) || (id is not null && _key is null)) return null;
        try
        {
            var e = new Dictionary<string, object>
            {
                ["name"] = name,
                ["event_id"] = Guid.NewGuid().ToString(),
                ["schema_version"] = 1,
                ["occurred_at"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            };
            if (action is not null) e["action"] = action;
            if (id is not null)
            {
                var key = _key;
                if (key is null) return null;
                using var mac = new HMACSHA256(key);
                var value = string.Join("\0", "debugbundle.security.v1", _version.ToString(CultureInfo.InvariantCulture), purpose, _tenant, id);
                var hash = mac.ComputeHash(Encoding.UTF8.GetBytes(value));
                var digest = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
                e[purpose + "_ref"] = new { key_version = _version, digest };
            }
            return JsonSerializer.Serialize(new { events = new[] { e } });
        }
        catch (Exception)
        {
            return null;
        }
    }
}
