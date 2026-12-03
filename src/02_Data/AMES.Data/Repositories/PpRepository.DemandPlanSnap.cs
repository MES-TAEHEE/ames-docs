using System.Data;
using AMES.Data.Connection;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

/// <summary>
/// 고객 주 계획 이력(PP_DemandPlanSnap · PP_DemandPlanSnapRow, 12-02). EOS 계획은 고객이 매일(하루에도 여러 번) 다시 계산해
/// 같은 주 수량이 기준일마다 바뀌는데 PP_DemandPlan 은 창을 덮어쓰므로, 받은 계획을 소스·기준일·차수마다 그대로 쌓는다.
/// 같은 소스·기준일·차수가 이미 있으면 저장하지 않는다(하루 여러 번 수집해도 차수가 바뀔 때만 쌓인다).
/// 행 테이블은 클러스터형 컬럼스토어 — 메모리 할당이 필요 없는 일반 INSERT(150행씩)로 넣는다(SqlBulkCopy 는 할당 대기, 12-02).
/// </summary>
public sealed partial class PpRepository
{
    public sealed record DemandPlanSnapCell(string? VendorCode, string ItemNo, short WeekNo, DateOnly WeekStart, decimal PlanQty,
                                            decimal? BaseQty, string? Unit, int PlanSeq);
    public sealed record DemandPlanSnapSave(bool Saved, int SnapId, int PlanSeq, int Rows);
    public sealed record DemandPlanSnapHead(int SnapId, string SourceKey, string CustomerId, DateOnly PlanDate, int PlanSeq,
                                            int ItemCount, int RowCount, int? RawBytes, DateTime FetchedAt);
    public sealed record DemandPlanSnapRowView(int SnapId, DateOnly PlanDate, int PlanSeq, DateTime FetchedAt, string ItemNo, string? ItemName,
                                               bool ItemExists, short WeekNo, DateOnly WeekStart, decimal PlanQty, decimal? BaseQty, string? Unit);

    public DemandPlanSnapSave SaveDemandPlanSnapshot(string sourceKey, string customerId, DateOnly planDate, string? rawJson,
        IReadOnlyList<DemandPlanSnapCell> cells, string actor)
    {
        if (cells.Count == 0) return new DemandPlanSnapSave(false, 0, 0, 0);
        var seq = cells.Max(c => c.PlanSeq);
        foreach (var c in cells)
            if (c.ItemNo.Length > 20) throw new ArgumentException($"품번 '{c.ItemNo}' 은 20자를 넘습니다.");

        using var conn = _f.OpenConnection();
        using var tx   = conn.BeginTransaction();
        try
        {
            using (var chk = new SqlCommand("""
                SELECT SnapID FROM dbo.PP_DemandPlanSnap WITH (UPDLOCK, HOLDLOCK)
                WHERE SourceKey = @Src AND PlanDate = @Date AND PlanSeq = @Seq;
                """, conn, tx))
            {
                ColumnParams.AddFilter(chk, "@Src",  "PP_DemandPlanSnap.SourceKey", sourceKey);
                ColumnParams.AddFilter(chk, "@Date", "PP_DemandPlanSnap.PlanDate",  planDate.ToDateTime(TimeOnly.MinValue));
                ColumnParams.AddFilter(chk, "@Seq",  "PP_DemandPlanSnap.PlanSeq",   seq);
                if (chk.ExecuteScalar() is int existing) { tx.Commit(); return new DemandPlanSnapSave(false, existing, seq, 0); }
            }

            int snapId;
            using (var hdr = new SqlCommand("""
                INSERT INTO dbo.PP_DemandPlanSnap (SourceKey, CustomerID, PlanDate, PlanSeq, ItemCount, [RowCount], RawBytes, RawJson, FetchedAt, CreatedBy)
                OUTPUT INSERTED.SnapID
                VALUES (@Src, @Cust, @Date, @Seq, @Items, @Rows, @Bytes, COMPRESS(@Raw), SYSDATETIME(), @By);
                """, conn, tx))
            {
                ColumnParams.Add(hdr, "@Src",   "PP_DemandPlanSnap.SourceKey",  sourceKey);
                ColumnParams.Add(hdr, "@Cust",  "PP_DemandPlanSnap.CustomerID", customerId);
                ColumnParams.Add(hdr, "@Date",  "PP_DemandPlanSnap.PlanDate",   planDate.ToDateTime(TimeOnly.MinValue));
                ColumnParams.Add(hdr, "@Seq",   "PP_DemandPlanSnap.PlanSeq",    seq);
                ColumnParams.Add(hdr, "@Items", "PP_DemandPlanSnap.ItemCount",  cells.Select(c => c.ItemNo).Distinct(StringComparer.OrdinalIgnoreCase).Count());
                ColumnParams.Add(hdr, "@Rows",  "PP_DemandPlanSnap.RowCount",   cells.Count);
                ColumnParams.Add(hdr, "@Bytes", "PP_DemandPlanSnap.RawBytes",   rawJson?.Length);
                ColumnParams.Add(hdr, "@By",    "PP_DemandPlanSnap.CreatedBy",  actor);
                // 원문은 nvarchar 로 보내 서버에서 COMPRESS(gzip) — 읽을 때 CAST(DECOMPRESS(RawJson) AS nvarchar(max))
                hdr.Parameters.Add("@Raw", SqlDbType.NVarChar, -1).Value = (object?)rawJson ?? DBNull.Value;
                snapId = (int)hdr.ExecuteScalar()!;
            }

            // 여러 행 INSERT VALUES 를 150행씩(매개변수 7×150 < 2100). SqlBulkCopy 는 컬럼스토어 압축용 메모리 할당(RESOURCE_SEMAPHORE)을
            // 받아야 해서 메모리가 빠듯한 서버(12-02 로컬 Express — 쿼리 메모리 9MB)에서 할당 대기로 30초 시간 초과가 났다.
            // 일반 INSERT 는 델타 저장소(행 저장)로 들어가 메모리 할당이 필요 없다.
            const int batch = 150;
            for (var start = 0; start < cells.Count; start += batch)
            {
                var part = cells.Skip(start).Take(batch).ToList();
                var sb = new System.Text.StringBuilder(
                    "INSERT INTO dbo.PP_DemandPlanSnapRow (SnapID, PlanDate, VendorCode, ItemNo, WeekNo, WeekStart, PlanQty, BaseQty, Unit, CreatedBy) VALUES ");
                using var ins = new SqlCommand { Connection = conn, Transaction = tx };
                ColumnParams.Add(ins, "@Snap", "PP_DemandPlanSnapRow.SnapID",    snapId);
                ColumnParams.Add(ins, "@Date", "PP_DemandPlanSnapRow.PlanDate",  planDate.ToDateTime(TimeOnly.MinValue));
                ColumnParams.Add(ins, "@By",   "PP_DemandPlanSnapRow.CreatedBy", actor);
                for (var i = 0; i < part.Count; i++)
                {
                    var c = part[i];
                    if (i > 0) sb.Append(',');
                    sb.Append($"(@Snap, @Date, @V{i}, @I{i}, @N{i}, @W{i}, @Q{i}, @B{i}, @U{i}, @By)");
                    ColumnParams.Add(ins, $"@V{i}", "PP_DemandPlanSnapRow.VendorCode", Cut(c.VendorCode, 20));
                    ColumnParams.Add(ins, $"@I{i}", "PP_DemandPlanSnapRow.ItemNo",     c.ItemNo);
                    ColumnParams.Add(ins, $"@N{i}", "PP_DemandPlanSnapRow.WeekNo",     c.WeekNo);
                    ColumnParams.Add(ins, $"@W{i}", "PP_DemandPlanSnapRow.WeekStart",  c.WeekStart.ToDateTime(TimeOnly.MinValue));
                    ColumnParams.Add(ins, $"@Q{i}", "PP_DemandPlanSnapRow.PlanQty",    c.PlanQty);
                    ColumnParams.Add(ins, $"@B{i}", "PP_DemandPlanSnapRow.BaseQty",    c.BaseQty);
                    ColumnParams.Add(ins, $"@U{i}", "PP_DemandPlanSnapRow.Unit",       Cut(c.Unit, 10));
                }
                ins.CommandText = sb.ToString();
                ins.ExecuteNonQuery();
            }
            tx.Commit();
            return new DemandPlanSnapSave(true, snapId, seq, cells.Count);
        }
        catch { tx.Rollback(); throw; }

        static string? Cut(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
    }

    /// <summary>이력 헤더 목록 — 최근 기준일·차수부터. sourceKey null = 전체.</summary>
    public List<DemandPlanSnapHead> ListDemandPlanSnapshots(string? sourceKey, int take = 500)
    {
        using var conn = _f.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT TOP (@Take) SnapID, SourceKey, CustomerID, PlanDate, PlanSeq, ItemCount, [RowCount], RawBytes, FetchedAt
            FROM   dbo.PP_DemandPlanSnap
            WHERE  (@Src IS NULL OR SourceKey = @Src)
            ORDER  BY PlanDate DESC, PlanSeq DESC, SnapID DESC;
            """, conn);
        cmd.Parameters.Add("@Take", SqlDbType.Int).Value = take;
        ColumnParams.AddFilter(cmd, "@Src", "PP_DemandPlanSnap.SourceKey", sourceKey);
        using var r = cmd.ExecuteReader();
        var list = new List<DemandPlanSnapHead>();
        while (r.Read())
            list.Add(new DemandPlanSnapHead(r.GetInt32(0), r.GetString(1), r.GetString(2), DateOnly.FromDateTime(r.GetDateTime(3)), r.GetInt32(4),
                r.GetInt32(5), r.GetInt32(6), r.IsDBNull(7) ? null : r.GetInt32(7), r.GetDateTime(8)));
        return list;
    }

    /// <summary>
    /// 이력 행 — snapIds 에 든 스냅샷들의 행(품번 필터 선택). 품명·등록 여부는 MD_Item 기준.
    /// </summary>
    public List<DemandPlanSnapRowView> ListDemandPlanSnapRows(IReadOnlyCollection<int> snapIds, string? itemNo = null)
    {
        if (snapIds.Count == 0) return new();
        using var conn = _f.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT s.SnapID, s.PlanDate, s.PlanSeq, s.FetchedAt, r.ItemNo, i.ItemName, CAST(CASE WHEN i.ItemNo IS NULL THEN 0 ELSE 1 END AS bit),
                   r.WeekNo, r.WeekStart, r.PlanQty, r.BaseQty, r.Unit
            FROM   dbo.PP_DemandPlanSnapRow r
            JOIN   dbo.PP_DemandPlanSnap s ON s.SnapID = r.SnapID
            LEFT   JOIN dbo.MD_Item i ON i.ItemNo = r.ItemNo
            WHERE  r.SnapID IN (SELECT CAST(value AS int) FROM STRING_SPLIT(@Ids, ','))
              AND  (@Item IS NULL OR r.ItemNo = @Item);
            """, conn);
        // ORDER BY 는 두지 않는다(12-02) — 정렬이 메모리 부여(RESOURCE_SEMAPHORE)를 기다려 126행 조회가 14초 걸렸다(없으면 5ms). 정렬은 아래 C# 에서
        cmd.Parameters.Add("@Ids", SqlDbType.VarChar, -1).Value = string.Join(',', snapIds);
        ColumnParams.AddFilter(cmd, "@Item", "PP_DemandPlanSnapRow.ItemNo", itemNo);
        using var r = cmd.ExecuteReader();
        var list = new List<DemandPlanSnapRowView>();
        while (r.Read())
            list.Add(new DemandPlanSnapRowView(r.GetInt32(0), DateOnly.FromDateTime(r.GetDateTime(1)), r.GetInt32(2), r.GetDateTime(3),
                r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetBoolean(6), r.GetInt16(7), DateOnly.FromDateTime(r.GetDateTime(8)),
                r.GetDecimal(9), r.IsDBNull(10) ? null : r.GetDecimal(10), r.IsDBNull(11) ? null : r.GetString(11)));
        return list.OrderBy(x => x.ItemNo, StringComparer.OrdinalIgnoreCase)
                   .ThenByDescending(x => x.PlanDate).ThenByDescending(x => x.PlanSeq).ThenByDescending(x => x.SnapId)
                   .ThenBy(x => x.WeekStart).ToList();
    }

    /// <summary>받은 응답 원문(압축 해제). 없으면 null.</summary>
    public string? GetDemandPlanSnapRaw(int snapId)
    {
        using var conn = _f.OpenConnection();
        using var cmd = new SqlCommand("SELECT CAST(DECOMPRESS(RawJson) AS nvarchar(max)) FROM dbo.PP_DemandPlanSnap WHERE SnapID = @Id;", conn);
        cmd.Parameters.Add("@Id", SqlDbType.Int).Value = snapId;
        return cmd.ExecuteScalar() as string;
    }
}
