using System.Data;
using AMES.Contracts.Dto;
using AMES.Data.Connection;
using AMES.Data.Services;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed partial class FinishedGoodsRepository
{
    public bool CanRegisterPdaDefect(string employeeNo)
    {
        using var conn = _factory.OpenConnection();
        return PdaDefectUser(conn, null, employeeNo) is not null;
    }

    private static string? PdaDefectUser(SqlConnection conn, SqlTransaction? tx, string employeeNo)
    {
        using var cmd = new SqlCommand("""
            SELECT TOP(1) UP.UserID
            FROM dbo.SYS_UserProfile UP JOIN dbo.AspNetUsers A ON A.Id=UP.UserID
            JOIN dbo.AspNetUserRoles U ON U.UserId=A.Id
            JOIN dbo.SYS_RolePermission P ON P.RoleID=U.RoleId AND P.ModuleCode='WEB'
            JOIN dbo.SYS_Screen S ON S.ScreenCode=P.ScreenCode AND S.ModuleCode=P.ModuleCode
            WHERE UP.EmployeeNo=@Employee AND COALESCE(UP.AccountStatus,'ACTIVE')='ACTIVE'
              AND (A.LockoutEnd IS NULL OR A.LockoutEnd<=SYSDATETIMEOFFSET())
              AND P.ScreenCode='FG-DEFECT' AND P.PermissionLevel LIKE '%A%'
              AND SUBSTRING(S.PermissionCriteria,3,1)<>'X';
            """, conn, tx);
        ColumnParams.AddFilter(cmd, "@Employee", "SYS_UserProfile.EmployeeNo", employeeNo);
        return cmd.ExecuteScalar() as string;
    }

    public PdaFgDefectLot ScanPdaDefect(string lotNo)
    {
        ValidatePdaDefectLotNo(lotNo);
        using var conn = _factory.OpenConnection();
        return ReadPdaDefectLot(conn, null, lotNo);
    }

    internal static void ValidatePdaDefectLotNo(string lotNo)
    {
        if (string.IsNullOrWhiteSpace(lotNo) || lotNo.Length > 40 || lotNo.Any(char.IsControl))
            throw new ArgumentException("Scan a product LOT barcode within 40 characters.");
    }

    internal static void ValidatePdaDefectStock(PdaFgDefectLot row, string? itemType,
        bool returnPending, bool onDelivery, string? usedByLot = null)
    {
        if (!string.Equals(itemType?.Trim(), "ASSY", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(itemType?.Trim(), "SUB", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Scan an individual ASSY finished product or SUB semi-finished product LOT.");
        if (row.DefectId.HasValue) return;
        if (usedByLot is not null)
            throw new InvalidOperationException($"This LOT was used in production LOT {usedByLot}. Check the consuming LOT before registering a defect.");
        if (returnPending)
            throw new InvalidOperationException("This customer return is awaiting inspection. Record its decision in Customer Returns.");
        if (onDelivery)
            throw new InvalidOperationException("This LOT is prepared for dispatch or loaded on a DCR. Remove it from dispatch/trailer loading before registering a defect.");
        if (row.Qty != 1)
            throw new InvalidOperationException("This LOT does not have one available product in inventory. Check its shipment and inventory history.");
        if (row.ProcessCode is not ("INJ" or "IMG" or "PNT") || row.ConfirmStatus != LotDefectRules.Confirmed)
            throw new InvalidOperationException("This LOT is not a confirmed production LOT eligible for defect registration.");
    }

    private static PdaFgDefectLot ReadPdaDefectLot(SqlConnection conn, SqlTransaction? tx, string lotNo)
    {
        if (tx is not null)
        {
            // Match production registration: reject DEFECT before reading its locked rework row.
            using var state = new SqlCommand("""
                SELECT COALESCE(P.ConfirmStatus,M.ConfirmStatus,N.ConfirmStatus,'')
                FROM dbo.tbl_Lot L WITH(UPDLOCK,HOLDLOCK)
                LEFT JOIN dbo.PR_PntLot P WITH(UPDLOCK,HOLDLOCK) ON P.LotID=L.LotID
                LEFT JOIN dbo.PR_ImgLot M WITH(UPDLOCK,HOLDLOCK) ON M.LotID=L.LotID
                LEFT JOIN dbo.PR_InjLot N WITH(UPDLOCK,HOLDLOCK) ON N.LotID=L.LotID
                WHERE L.LotCode=@Lot;
                """, conn, tx);
            ColumnParams.AddFilter(state, "@Lot", "tbl_Lot.LotCode", lotNo);
            if (state.ExecuteScalar() as string is LotDefectRules.Defect or LotDefectRules.Scrapped or LotDefectRules.LegacyNgConfirmed)
                throw new InvalidOperationException("This LOT is already awaiting defect disposition or has been scrapped. Scan it again to view its current status.");
        }
        var sql = """
            SET QUOTED_IDENTIFIER ON;
            SET ANSI_NULLS ON;
            SELECT L.LotID,L.LotCode,L.ItemNo,I.ItemName,I.ItemType,I.DefaultUOM,
                W.Qty,W.LocationNo,W.PalletNo,
                CASE WHEN P.LotID IS NOT NULL THEN 'PNT' WHEN M.LotID IS NOT NULL THEN 'IMG'
                     WHEN N.LotID IS NOT NULL THEN 'INJ' ELSE '' END ProcessCode,
                COALESCE(P.ConfirmStatus,M.ConfirmStatus,N.ConfirmStatus,'') ConfirmStatus,
                D.DefectID,D.ReasonNote,L.LineID,COALESCE(L.ProducedAt,RH.EntryAt) ProducedAt,RH.ShiftCode,
                (SELECT TOP(1) Child.LotCode FROM dbo.tbl_Lot Child WITH(UPDLOCK,HOLDLOCK)
                    WHERE Child.ParentLotID=L.LotID AND Child.ProcessCode='IMG' ORDER BY Child.LotID) UsedByLot,
                CAST(CASE WHEN EXISTS(SELECT 1 FROM dbo.FG_CustomerReturn R WITH(HOLDLOCK)
                    WHERE R.LotNo=L.LotCode COLLATE DATABASE_DEFAULT AND R.Status IN('Open','Inspecting')) THEN 1 ELSE 0 END AS bit) ReturnPending,
                CAST(CASE WHEN EXISTS(SELECT 1 FROM dbo.FG_DeliveryLoad X WITH(UPDLOCK,HOLDLOCK)
                    WHERE X.LotNo=L.LotCode COLLATE DATABASE_DEFAULT AND X.ShipmentID IS NULL) THEN 1 ELSE 0 END AS bit) OnDelivery
            FROM dbo.tbl_Lot L WITH(UPDLOCK,HOLDLOCK)
            LEFT JOIN dbo.MD_Item I ON I.ItemNo=L.ItemNo
            LEFT JOIN dbo.PR_PntLot P WITH(UPDLOCK,HOLDLOCK) ON P.LotID=L.LotID
            LEFT JOIN dbo.PR_ImgLot M WITH(UPDLOCK,HOLDLOCK) ON M.LotID=L.LotID
            LEFT JOIN dbo.PR_InjLot N WITH(UPDLOCK,HOLDLOCK) ON N.LotID=L.LotID
            LEFT JOIN dbo.WH_Inventory W WITH(UPDLOCK,HOLDLOCK) ON W.LotNo=L.LotCode COLLATE DATABASE_DEFAULT
            OUTER APPLY(SELECT TOP(1) EntryAt,ShiftCode FROM dbo.PR_ProductionResult
                WHERE LotID=L.LotID AND GoodQty>0 ORDER BY EntryAt,ResultID) RH
            OUTER APPLY(SELECT TOP(1) DefectID,ReasonNote FROM dbo.PR_DefectDetail WITH(HOLDLOCK)
                WHERE LotID=L.LotID AND Disposition IS NULL ORDER BY DefectID DESC) D
            WHERE L.LotCode=@Lot;
            """;
        if (tx is null) sql = sql.Replace(" WITH(UPDLOCK,HOLDLOCK)", "").Replace(" WITH(HOLDLOCK)", "");
        using var cmd = new SqlCommand(sql, conn, tx);
        ColumnParams.AddFilter(cmd, "@Lot", "tbl_Lot.LotCode", lotNo);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new InvalidOperationException("Production LOT was not found. Scan an individual ASSY or SUB LOT barcode.");
        var row = new PdaFgDefectLot(r.GetString(1), r["ItemNo"] as string ?? "", r["ItemName"] as string,
            r["Qty"] is decimal qty ? qty : 0, r["DefaultUOM"] as string ?? "EA",
            r["LocationNo"] as string, r["PalletNo"] as string, r.GetInt32(0), r["ProcessCode"] as string ?? "",
            r["ConfirmStatus"] as string ?? "", r["DefectID"] as int?, r["ReasonNote"] as string,
            r["ItemType"] as string, r["LineID"] as string, r["ProducedAt"] as DateTime?, r["ShiftCode"] as string);
        ValidatePdaDefectStock(row, row.ItemType, (bool)r["ReturnPending"], (bool)r["OnDelivery"], r["UsedByLot"] as string);
        return row;
    }

    public PdaFgDefectResult RegisterPdaDefect(PdaFgDefectRequest input, string employeeNo, int sessionId)
    {
        ValidatePdaDefectLotNo(input.LotNo);
        var reason = ValidateDefectReason(input.Reason);
        CheckActor(employeeNo);
        var attachments = input.AdditionalPhotos ?? [];
        if (input.RequestId == Guid.Empty || !ValidDefectPhoto(input.Photo, input.PhotoType)
            || attachments.Count >= PdaFgDefectPhoto.MaxCount
            || attachments.Any(photo => photo is null || !ValidDefectPhoto(photo.Bytes, photo.ContentType)))
            throw new ArgumentException($"Add 1 to {PdaFgDefectPhoto.MaxCount} JPEG or PNG defect photos.");
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction(IsolationLevel.Serializable);
        Gate(conn, tx);
        var userId = PdaDefectUser(conn, tx, employeeNo)
            ?? throw new UnauthorizedAccessException("You do not have the Inventory Defect permission.");

        // A retry after a lost response returns the original registration without reversing production twice.
        using (var retry = new SqlCommand("""
            SELECT D.DefectID,L.LotCode,D.RegisteredBy,COALESCE(NULLIF(D.Disposition,''),'PENDING') Status,
                D.ReasonNote
            FROM dbo.FG_DefectPhoto P WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.PR_DefectDetail D ON D.DefectID=P.DefectID
            JOIN dbo.tbl_Lot L ON L.LotID=D.LotID WHERE P.RequestID=@Request;
            """, conn, tx))
        {
            retry.Parameters.Add("@Request", SqlDbType.UniqueIdentifier).Value = input.RequestId;
            using var r = retry.ExecuteReader();
            if (r.Read())
            {
                if (r.GetString(1) != input.LotNo || r["RegisteredBy"] as string != employeeNo
                    || r["ReasonNote"] as string != reason)
                    throw new InvalidOperationException("This photo request has already been used. Scan the LOT again.");
                var result = new PdaFgDefectResult(r.GetInt32(0), input.LotNo, r.GetString(3));
                r.Close();
                var savedPhotos = ReadPdaDefectPhotos(conn, tx, result.DefectId);
                if (savedPhotos.Count != attachments.Count + 1
                    || !MatchesPhoto(savedPhotos[0], input.Photo, input.PhotoType)
                    || attachments.Where((photo, index) =>
                        !MatchesPhoto(savedPhotos[index + 1], photo.Bytes, photo.ContentType)).Any())
                    throw new InvalidOperationException("This photo request has already been used. Scan the LOT again.");
                tx.Commit();
                return result;
            }
        }
        var row = ReadPdaDefectLot(conn, tx, input.LotNo);
        if (row.DefectId.HasValue) throw new InvalidOperationException("This LOT is already awaiting defect disposition.");
        if (row.PartNo != input.PartNo || row.Qty != input.ExpectedQty
            || (row.LocationNo ?? "") != (input.ExpectedLocation ?? "") || (row.PalletNo ?? "") != (input.ExpectedPallet ?? ""))
            throw new InvalidOperationException("LOT quantity, pallet or location changed. Scan the LOT again before registering the defect.");

        var (resultId, reversalId, woId) = LotDefectWriter.ReverseConfirmedResult(conn, tx, row.LotId,
            row.LineId ?? "", employeeNo, sessionId, employeeNo);
        using var insert = new SqlCommand("""
            INSERT dbo.PR_DefectDetail(ResultID,WoID,LotID,ProcessCode,Qty,ReasonNote,
                PriorStatus,ReversalResultID,DetectedAt,RegisteredBy,StationCode,CreatedBy,CreatedTS)
            OUTPUT INSERTED.DefectID
            SELECT @Result,@Wo,@Lot,@Process,1,@Reason,'CONFIRMED',@Reversal,SYSDATETIME(),@Actor,
                StationCode,@Actor,SYSDATETIME() FROM dbo.tbl_Lot WHERE LotID=@Lot;
            UPDATE dbo.tbl_Lot SET Status='DEFECT',QualityFlag='NG',ModifiedBy=@Actor,ModifiedTS=SYSDATETIME() WHERE LotID=@Lot;
            UPDATE dbo.PR_InjLot SET ConfirmStatus='DEFECT',ModifiedBy=@Actor,ModifiedTS=SYSDATETIME() WHERE LotID=@Lot AND @Process='INJ';
            UPDATE dbo.PR_ImgLot SET ConfirmStatus='DEFECT',ModifiedBy=@Actor,ModifiedTS=SYSDATETIME() WHERE LotID=@Lot AND @Process='IMG';
            UPDATE dbo.PR_PntLot SET ConfirmStatus='DEFECT',ModifiedBy=@Actor,ModifiedTS=SYSDATETIME() WHERE LotID=@Lot AND @Process='PNT';
            """, conn, tx);
        ColumnParams.Add(insert, "@Result", "PR_DefectDetail.ResultID", (object?)resultId ?? DBNull.Value);
        ColumnParams.Add(insert, "@Wo", "PR_DefectDetail.WoID", (object?)woId ?? DBNull.Value);
        ColumnParams.Add(insert, "@Lot", "PR_DefectDetail.LotID", row.LotId);
        ColumnParams.Add(insert, "@Process", "PR_DefectDetail.ProcessCode", row.ProcessCode);
        ColumnParams.Add(insert, "@Reason", "PR_DefectDetail.ReasonNote", reason);
        ColumnParams.Add(insert, "@Reversal", "PR_DefectDetail.ReversalResultID", (object?)reversalId ?? DBNull.Value);
        ColumnParams.Add(insert, "@Actor", "PR_DefectDetail.CreatedBy", employeeNo);
        var id = Convert.ToInt32(insert.ExecuteScalar());
        using (var image = new SqlCommand("""
            INSERT dbo.FG_DefectPhoto(DefectID,RequestID,ContentType,Photo,CreatedBy,CreatedTS)
            VALUES(@Id,@Request,@Type,@Photo,@Actor,SYSDATETIME());
            UPDATE dbo.PR_DefectDetail SET PhotoUrl=CONCAT('/api/fg/defects/',@Id,'/photo') WHERE DefectID=@Id;
            """, conn, tx))
        {
            ColumnParams.Add(image, "@Id", "FG_DefectPhoto.DefectID", id);
            ColumnParams.Add(image, "@Request", "FG_DefectPhoto.RequestID", input.RequestId);
            ColumnParams.Add(image, "@Type", "FG_DefectPhoto.ContentType", input.PhotoType);
            ColumnParams.Add(image, "@Photo", "FG_DefectPhoto.Photo", input.Photo);
            ColumnParams.Add(image, "@Actor", "PR_DefectDetail.CreatedBy", employeeNo);
            image.ExecuteNonQuery();
        }
        if (attachments.Count > 0)
            SavePdaDefectAttachments(conn, tx, id, employeeNo, attachments);

        PalletStockRepository.Unload(conn, tx, row.LotId, row.LotNo, row.PartNo,
            "FG_DEFECT_REG", $"Defect #{id} awaiting disposition", employeeNo, employeeNo, transactionType: "ADJ");
        using var audit = new SqlCommand("""
            INSERT dbo.SYS_AuditLog(EventTS,ActorUserID,ModuleCode,ScreenCode,ActionType,TargetEntity,TargetID,
                Result,Note,CreatedBy,CreatedTS)
            VALUES(SYSDATETIME(),@User,'FG','FG-DEFECT','CREATE','PR_DefectDetail',CONVERT(varchar(20),@Id),
                'OK',@Reason,@Actor,SYSDATETIME());
            """, conn, tx);
        ColumnParams.Add(audit, "@User", "SYS_AuditLog.ActorUserID", userId);
        audit.Parameters.Add("@Id", SqlDbType.Int).Value = id;
        ColumnParams.Add(audit, "@Reason", "SYS_AuditLog.Note", reason);
        ColumnParams.Add(audit, "@Actor", "SYS_AuditLog.CreatedBy", employeeNo);
        audit.ExecuteNonQuery();
        tx.Commit();
        return new(id, row.LotNo, "PENDING");
    }

    private static bool ValidDefectPhoto(byte[]? bytes, string? contentType) =>
        bytes is { Length: >= 20 and <= PdaFgDefectPhoto.MaxBytes } && contentType is "image/jpeg" or "image/png";

    private static bool MatchesPhoto(PdaFgDefectPhoto saved, byte[] bytes, string type) =>
        saved.ContentType == type && saved.Bytes.AsSpan().SequenceEqual(bytes);

    private static void SavePdaDefectAttachments(SqlConnection conn, SqlTransaction tx, int id, string actor,
        IReadOnlyList<PdaFgDefectPhoto> photos)
    {
        using var cmd = new SqlCommand("""
            INSERT dbo.FG_DefectPhotoAttachment(DefectID,PhotoNo,ContentType,Photo,CreatedBy)
            VALUES(@Id,@No,@Type,@Photo,@Actor);
            """, conn, tx);
        ColumnParams.Add(cmd, "@Id", "FG_DefectPhoto.DefectID", id);
        ColumnParams.Add(cmd, "@Actor", "FG_DefectPhoto.CreatedBy", actor);
        var number = cmd.Parameters.Add("@No", SqlDbType.TinyInt);
        var type = cmd.Parameters.Add("@Type", SqlDbType.VarChar, 20);
        var bytes = cmd.Parameters.Add("@Photo", SqlDbType.VarBinary, -1);
        for (var index = 0; index < photos.Count; index++)
        {
            number.Value = (byte)(index + 2);
            type.Value = photos[index].ContentType;
            bytes.Value = photos[index].Bytes;
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<PdaFgDefectPhoto> PdaDefectPhotos(int id)
    {
        using var conn = _factory.OpenConnection();
        return ReadPdaDefectPhotos(conn, null, id);
    }

    private static IReadOnlyList<PdaFgDefectPhoto> ReadPdaDefectPhotos(SqlConnection conn, SqlTransaction? tx, int id)
    {
        using var cmd = new SqlCommand("""
            SELECT 1 AS PhotoNo,Photo,ContentType FROM dbo.FG_DefectPhoto WHERE DefectID=@Id
            UNION ALL
            SELECT PhotoNo,Photo,ContentType FROM dbo.FG_DefectPhotoAttachment WHERE DefectID=@Id
            ORDER BY PhotoNo;
            """, conn, tx);
        ColumnParams.AddFilter(cmd, "@Id", "PR_DefectDetail.DefectID", id);
        using var r = cmd.ExecuteReader();
        var photos = new List<PdaFgDefectPhoto>();
        while (r.Read()) photos.Add(new((byte[])r[1], r.GetString(2)));
        return photos;
    }

    public (byte[] Bytes, string ContentType)? PdaDefectPhoto(int id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT Photo,ContentType FROM dbo.FG_DefectPhoto WHERE DefectID=@Id;", conn);
        ColumnParams.AddFilter(cmd, "@Id", "PR_DefectDetail.DefectID", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ((byte[])r[0], r.GetString(1)) : null;
    }
}
