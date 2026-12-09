using System.Data;
using System.Security.Cryptography;
using AMES.Contracts.Dto;
using AMES.Data.Connection;

namespace AMES.Data.Repositories;

public sealed class PdaBuildRepository(AmesConnectionFactory factory)
{
    public const int MaxApkBytes = 128 * 1024 * 1024;

    public sealed record BuildRow(int VersionCode, string VersionName, long Size, DateTime UploadedAtUtc, string UploadedBy);

    public async Task<PdaBuildVersionDto?> LatestAsync(CancellationToken ct = default)
    {
        await using var conn = factory.CreateConnection();
        await conn.OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT TOP (1) VersionCode, VersionName FROM dbo.SYS_PdaBuild ORDER BY VersionCode DESC";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetInt32(0), reader.GetString(1)) : null;
    }

    public async Task<List<BuildRow>> ListAsync(CancellationToken ct = default)
    {
        await using var conn = factory.CreateConnection();
        await conn.OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT VersionCode, VersionName, DATALENGTH(Apk), UploadedAtUtc, UploadedBy
            FROM dbo.SYS_PdaBuild ORDER BY VersionCode DESC
            """;
        var rows = new List<BuildRow>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2), reader.GetDateTime(3), reader.GetString(4)));
        return rows;
    }

    public async Task AddAsync(PdaBuildVersionDto build, byte[] apk, string actor, CancellationToken ct = default)
    {
        await using var conn = factory.CreateConnection();
        await conn.OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT dbo.SYS_PdaBuild (VersionCode, VersionName, Sha256, Apk, UploadedBy)
            VALUES (@Code, @Version, @Sha, @Apk, @Actor)
            """;
        cmd.Parameters.Add("@Code", SqlDbType.Int).Value = build.VersionCode;
        cmd.Parameters.Add("@Version", SqlDbType.NVarChar, 64).Value = build.VersionName;
        cmd.Parameters.Add("@Sha", SqlDbType.Char, 64).Value = Convert.ToHexString(SHA256.HashData(apk));
        cmd.Parameters.Add("@Apk", SqlDbType.VarBinary, -1).Value = apk;
        cmd.Parameters.Add("@Actor", SqlDbType.VarChar, 20).Value = actor;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<byte[]?> GetApkAsync(int versionCode, CancellationToken ct = default)
    {
        await using var conn = factory.CreateConnection();
        await conn.OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Apk FROM dbo.SYS_PdaBuild WHERE VersionCode = @Code";
        cmd.Parameters.Add("@Code", SqlDbType.Int).Value = versionCode;
        return await cmd.ExecuteScalarAsync(ct) as byte[];
    }

    public async Task<bool> CopyApkAsync(int versionCode, Stream destination, Action<long> prepare, CancellationToken ct)
    {
        await using var conn = factory.CreateConnection();
        await conn.OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DATALENGTH(Apk), Apk FROM dbo.SYS_PdaBuild WHERE VersionCode = @Code";
        cmd.Parameters.Add("@Code", SqlDbType.Int).Value = versionCode;
        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess | CommandBehavior.SingleRow, ct);
        if (!await reader.ReadAsync(ct)) return false;

        prepare(reader.GetInt64(0));
        await using var apk = reader.GetStream(1);
        await apk.CopyToAsync(destination, ct);
        return true;
    }

    public async Task<bool> DeleteAsync(BuildRow build, CancellationToken ct = default)
    {
        await using var conn = factory.CreateConnection();
        await conn.OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE dbo.SYS_PdaBuild WHERE VersionCode = @Code AND UploadedAtUtc = @UploadedAtUtc;";
        cmd.Parameters.Add("@Code", SqlDbType.Int).Value = build.VersionCode;
        cmd.Parameters.Add("@UploadedAtUtc", SqlDbType.DateTime2).Value = build.UploadedAtUtc;
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }
}
