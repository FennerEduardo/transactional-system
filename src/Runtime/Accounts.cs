using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using transactionalsystem.Domain.Kernel;
using Npgsql;

namespace transactionalsystem.Runtime;

/// <summary>A user of the identity service: what the sign-in returns and the token carries.</summary>
public sealed record Account(string Id, string TenantId, string Email, string? Name, IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions);

public sealed class ConflictException(string message) : Exception(message);

/// <summary>
/// Accounts of the identity service: users are aggregates of type User in the same tables (the reads list them; the
/// password hash is a field of its own, never returned). Registration, sign-in and roles.
/// </summary>
public sealed class AccountService
{
    private const int Iterations = 120000;
    private static readonly Regex Email = new(@"^[^\s@]+@[^\s@]+\.[^\s@]+$");
    private static readonly HashSet<string> NotProfile = ["password", "password_confirmation", "roles", "permissions", "tenant"];
    private readonly NpgsqlDataSource _db;
    private readonly string _s;

    public AccountService(NpgsqlDataSource db, string? schema = null)
    {
        _db = db;
        _s = Schema.Name(schema);
    }

    /// <summary>pbkdf2_sha256$&lt;iterations&gt;$&lt;salt&gt;$&lt;hash&gt; (base64): the format every stack of gherkin-ai reads.</summary>
    public static string HashPassword(string password, byte[]? salt = null, int iterations = Iterations)
    {
        salt ??= RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2_sha256${iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string password, string? stored)
    {
        var parts = (stored ?? "").Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2_sha256" || !int.TryParse(parts[1], out var iterations)) return false;
        try
        {
            var expected = Convert.FromBase64String(parts[3]);
            var given = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), Convert.FromBase64String(parts[2]), iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(given, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static List<string> Strings(JsonElement? v) => v is not { } e ? []
        : e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().Select(x => x.ToString()).ToList()
        : e.ValueKind == JsonValueKind.String ? e.GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
        : [];

    private static List<string> FromEnv(string? value) => (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static Account ToAccount(string tenantId, string id, Dictionary<string, JsonElement> data) =>
        new(id, tenantId, data.TryGetValue("email", out var e) ? e.ToString() : "", data.TryGetValue("name", out var n) ? n.ToString() : null,
            Strings(data.TryGetValue("roles", out var r) ? r : null), Strings(data.TryGetValue("permissions", out var p) ? p : null));

    private async Task<(string Id, Dictionary<string, JsonElement> Data)?> FindAsync(string tenantId, string email)
    {
        await using var cmd = _db.CreateCommand($"SELECT id, data FROM {_s}.ghk_aggregates WHERE tenant_id = $1 AND aggregate_type = 'User' AND NOT deleted AND lower(data::jsonb ->> 'email') = lower($2)");
        cmd.Parameters.Add(new() { Value = tenantId });
        cmd.Parameters.Add(new() { Value = email });
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? (reader.GetString(0), CommandService.ParseData(reader.GetString(1))) : null;
    }

    /// <summary>Creates a user (ConflictException when the email is taken in the tenant). New users get GHK_DEFAULT_ROLES.</summary>
    public async Task<Account> RegisterAsync(string tenantId, IReadOnlyDictionary<string, JsonElement> input, IReadOnlyList<string>? roles = null)
    {
        var email = input.TryGetValue("email", out var e) ? e.ToString().Trim() : "";
        var password = input.TryGetValue("password", out var pw) ? pw.ToString() : "";
        var errors = new List<string>();
        if (!Email.IsMatch(email)) errors.Add("email must be a valid email");
        if (password.Length < 8) errors.Add("password must be at least 8");
        if (errors.Count > 0) throw new DomainValidationException(string.Join("; ", errors));
        if (await FindAsync(tenantId, email) is not null) throw new ConflictException($"{email} is already registered");
        var granted = roles ?? FromEnv(Environment.GetEnvironmentVariable("GHK_DEFAULT_ROLES"));
        var data = input.Where(kv => !kv.Key.StartsWith('_') && !NotProfile.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        data["email"] = JsonSerializer.SerializeToElement(email);
        data["roles"] = JsonSerializer.SerializeToElement(granted);
        data["permissions"] = JsonSerializer.SerializeToElement(Array.Empty<string>());
        data["_password"] = JsonSerializer.SerializeToElement(HashPassword(password));
        var id = Guid.NewGuid().ToString();
        await using var conn = await _db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await CommandService.Exec(conn, $"INSERT INTO {_s}.ghk_aggregates (tenant_id, aggregate_type, id, state, version, data) VALUES ($1, 'User', $2, 'ACTIVE', 1, $3)", CancellationToken.None, tenantId, id, JsonSerializer.Serialize(data));
        await CommandService.Exec(conn, $"INSERT INTO {_s}.ghk_outbox (id, tenant_id, aggregate_id, event_type, payload) VALUES ($1, $2, $3, 'UserRegistered', $4)", CancellationToken.None,
            Guid.NewGuid().ToString(), tenantId, id, JsonSerializer.Serialize(new { type = "UserRegistered", aggregateId = id, version = 1, payload = new { email, roles = granted } }));
        await tx.CommitAsync();
        return ToAccount(tenantId, id, data);
    }

    /// <summary>
    /// The account of valid credentials, else null. A bcrypt hash imported from the monolith ($2y$, $2a$, $2b$) is
    /// accepted once and replaced by the service's own PBKDF2 hash.
    /// </summary>
    public async Task<Account?> AuthenticateAsync(string tenantId, string email, string password)
    {
        var user = await FindAsync(tenantId, email);
        if (user is not { } u) return null;
        var stored = u.Data.TryGetValue("_password", out var h) ? h.GetString() ?? "" : "";
        if (Regex.IsMatch(stored, @"^\$2[aby]\$"))
        {
            if (!BCrypt.Net.BCrypt.Verify(password, Regex.Replace(stored, @"^\$2y\$", "$$2a$$"))) return null;
            await using var rehash = _db.CreateCommand($"UPDATE {_s}.ghk_aggregates SET data = jsonb_set(data::jsonb, '{{_password}}', to_jsonb($3::text))::text WHERE tenant_id = $1 AND aggregate_type = 'User' AND id = $2");
            rehash.Parameters.Add(new() { Value = tenantId });
            rehash.Parameters.Add(new() { Value = u.Id });
            rehash.Parameters.Add(new() { Value = HashPassword(password) });
            await rehash.ExecuteNonQueryAsync();
            return ToAccount(tenantId, u.Id, u.Data);
        }
        return VerifyPassword(password, stored) ? ToAccount(tenantId, u.Id, u.Data) : null;
    }

    /// <summary>
    /// The monolith's users with the hash they have (password_hash: bcrypt or PBKDF2) or a password, their roles and
    /// their old id (kept as legacy_id). An email already registered in the tenant is skipped.
    /// </summary>
    public async Task<(int Imported, List<string> Skipped)> ImportAsync(string tenantId, IEnumerable<Dictionary<string, JsonElement>> users)
    {
        var imported = 0;
        var skipped = new List<string>();
        foreach (var u in users)
        {
            string Text(string k) => u.TryGetValue(k, out var v) && v.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined ? v.ToString() : "";
            var email = Text("email").Trim();
            var hash = Text("password_hash") is { Length: > 0 } ph ? ph : Text("passwordHash") is { Length: > 0 } ph2 ? ph2 : Text("password") is { Length: > 0 } pw ? HashPassword(pw) : "";
            if (email.Length == 0 || hash.Length == 0 || await FindAsync(tenantId, email) is not null) { skipped.Add(email.Length > 0 ? email : "(no email)"); continue; }
            var data = u.Where(kv => !kv.Key.StartsWith('_') && kv.Key is not ("id" or "password" or "password_hash" or "passwordHash" or "roles" or "permissions")).ToDictionary(kv => kv.Key, kv => kv.Value);
            data["email"] = JsonSerializer.SerializeToElement(email);
            data["roles"] = JsonSerializer.SerializeToElement(Strings(u.TryGetValue("roles", out var r) ? r : null));
            data["permissions"] = JsonSerializer.SerializeToElement(Strings(u.TryGetValue("permissions", out var p) ? p : null));
            if (u.ContainsKey("id")) data["legacy_id"] = JsonSerializer.SerializeToElement(Text("id"));
            data["_password"] = JsonSerializer.SerializeToElement(hash);
            await using var insert = _db.CreateCommand($"INSERT INTO {_s}.ghk_aggregates (tenant_id, aggregate_type, id, state, version, data) VALUES ($1, 'User', $2, 'ACTIVE', 1, $3)");
            insert.Parameters.Add(new() { Value = tenantId });
            insert.Parameters.Add(new() { Value = Guid.NewGuid().ToString() });
            insert.Parameters.Add(new() { Value = JsonSerializer.Serialize(data) });
            await insert.ExecuteNonQueryAsync();
            imported++;
        }
        return (imported, skipped);
    }

    /// <summary>Replaces a user's roles and permissions (null when the user does not exist in the tenant).</summary>
    public async Task<Account?> GrantAsync(string tenantId, string userId, IReadOnlyList<string> roles, IReadOnlyList<string> permissions)
    {
        await using var cmd = _db.CreateCommand($"UPDATE {_s}.ghk_aggregates SET data = (data::jsonb || jsonb_build_object('roles', $3::jsonb, 'permissions', $4::jsonb))::text, version = version + 1, updated_at = now() WHERE tenant_id = $1 AND aggregate_type = 'User' AND id = $2 AND NOT deleted RETURNING id, data");
        cmd.Parameters.Add(new() { Value = tenantId });
        cmd.Parameters.Add(new() { Value = userId });
        cmd.Parameters.Add(new() { Value = JsonSerializer.Serialize(roles) });
        cmd.Parameters.Add(new() { Value = JsonSerializer.Serialize(permissions) });
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ToAccount(tenantId, reader.GetString(0), CommandService.ParseData(reader.GetString(1))) : null;
    }

    /// <summary>GHK_ADMIN_EMAIL / GHK_ADMIN_PASSWORD: the first administrator, with GHK_ADMIN_ROLES (default admin). Idempotent.</summary>
    public async Task BootstrapAdminAsync()
    {
        var email = Environment.GetEnvironmentVariable("GHK_ADMIN_EMAIL");
        var password = Environment.GetEnvironmentVariable("GHK_ADMIN_PASSWORD");
        if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password)) return;
        var tenant = Environment.GetEnvironmentVariable("GHK_DEFAULT_TENANT") is { Length: > 0 } t ? t : "default";
        var roles = FromEnv(Environment.GetEnvironmentVariable("GHK_ADMIN_ROLES") is { Length: > 0 } r ? r : "admin");
        if (await FindAsync(tenant, email) is { } existing)
        {
            var current = Strings(existing.Data.TryGetValue("roles", out var cr) ? cr : null);
            await GrantAsync(tenant, existing.Id, current.Union(roles).ToList(), Strings(existing.Data.TryGetValue("permissions", out var cp) ? cp : null));
            return;
        }
        var input = new Dictionary<string, JsonElement>
        {
            ["email"] = JsonSerializer.SerializeToElement(email),
            ["password"] = JsonSerializer.SerializeToElement(password),
            ["name"] = JsonSerializer.SerializeToElement("Administrator")
        };
        await RegisterAsync(tenant, input, roles);
    }
}
