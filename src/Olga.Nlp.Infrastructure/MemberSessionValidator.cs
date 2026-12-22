using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Olga.Nlp.Application;
namespace Olga.Nlp.Infrastructure;

public sealed class MemberSessionValidator(NlpDbContext db) : IMemberSessionValidator, IAdminActorResolver
{
    public async Task<MemberSessionIdentity?> ValidateAsync(string token, CancellationToken ct)
    {
        if (token.Length != 68 || !token.StartsWith("olg_", StringComparison.Ordinal) || !db.Database.IsRelational()) return null;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var command = new NpgsqlCommand("SELECT session_id,member_id FROM iam.resolve_member_session(@token_hash)", (NpgsqlConnection)db.Database.GetDbConnection());
            command.Parameters.AddWithValue("token_hash", NpgsqlDbType.Text, hash);
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct) ? new(reader.GetString(0), reader.GetString(1)) : null;
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }
    public async Task<string?> ResolveAsync(string tenant, string subject, CancellationToken ct)
    {
        if (!db.Database.IsRelational()) return null;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(subject))).ToLowerInvariant();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var command = new NpgsqlCommand("SELECT admin_principal_id FROM iam.admin_principal WHERE identity_provider='ENTRA' AND provider_tenant_id=@tenant AND provider_subject_hash=@hash AND status='ACTIVE'", (NpgsqlConnection)db.Database.GetDbConnection());
            command.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, tenant);
            command.Parameters.AddWithValue("hash", NpgsqlDbType.Char, hash);
            return await command.ExecuteScalarAsync(ct) as string;
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }
}
