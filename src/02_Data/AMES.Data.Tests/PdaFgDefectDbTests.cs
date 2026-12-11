using AMES.Contracts.Dto;
using AMES.Contracts.Enums;
using AMES.Data.Connection;
using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;
using System.Data;
using Xunit;

namespace AMES.Data.Tests;

public sealed class PdaFgDefectDbTests
{
    [SkippableFact]
    public void Registration_photo_retry_and_rejection_are_atomic_on_a_local_clone()
    {
        var connection = Environment.GetEnvironmentVariable("AMES_PDA_DEFECT_TEST_CONN");
        Skip.If(string.IsNullOrWhiteSpace(connection) || Environment.GetEnvironmentVariable("AMES_PDA_DEFECT_TEST_WRITE") != "1",
            "Requires explicit opt-in for dedicated test LOT writes on a local AMES_TEST_PDA_ clone.");
        var cs = new SqlConnectionStringBuilder(connection!);
        Assert.True(cs.DataSource is "localhost" or "localhost,1433" or @"localhost\SQLEXPRESS");
        Assert.StartsWith("AMES_TEST_PDA_", cs.InitialCatalog);
        var factory = new AmesConnectionFactory(connection!);
        var repo = new FinishedGoodsRepository(factory);
        using var conn = factory.OpenConnection();
        string actor, part;
        using (var cmd = new SqlCommand("""
            SELECT TOP(1) UP.EmployeeNo FROM dbo.SYS_UserProfile UP JOIN dbo.AspNetUsers A ON A.Id=UP.UserID
            JOIN dbo.AspNetUserRoles U ON U.UserId=A.Id JOIN dbo.SYS_RolePermission P ON P.RoleID=U.RoleId
            WHERE UP.AccountStatus='ACTIVE' AND (A.LockoutEnd IS NULL OR A.LockoutEnd<=SYSDATETIMEOFFSET())
                AND P.ModuleCode='WEB' AND P.ScreenCode='FG-DEFECT' AND P.PermissionLevel LIKE '%A%'
                AND NULLIF(UP.EmployeeNo,'') IS NOT NULL;
            """, conn)) actor = cmd.ExecuteScalar() as string ?? throw new InvalidOperationException("No existing permitted test actor is available.");
        using (var cmd = new SqlCommand("SELECT TOP(1) ItemNo FROM dbo.MD_Item WHERE ItemType='ASSY' AND ActiveFlag=1 ORDER BY ItemNo;", conn))
            part = cmd.ExecuteScalar() as string ?? throw new InvalidOperationException("No ASSY master is available.");
        var names = new[] { "T-FGD-" + Guid.NewGuid().ToString("N")[..20], "T-FGD-" + Guid.NewGuid().ToString("N")[..20] };
        var ids = new List<int>();
        try
        {
            foreach (var name in names)
            {
                using var seedTx = conn.BeginTransaction();
                using var cmd = new SqlCommand("""
                    DECLARE @Id int;
                    INSERT dbo.tbl_Lot(LotCode,ItemNo,LineID,ProcessCode,Status,QualityFlag,CreatedBy,CreatedTS)
                    VALUES(@Code,@Part,'T-PDA-FGDEF','IMG','CONFIRMED','OK',@Actor,SYSDATETIME());
                    SET @Id=CONVERT(int,SCOPE_IDENTITY());
                    INSERT dbo.PR_ImgLot(LotID,ConfirmStatus,PrintedCount,CreatedBy,CreatedTS)
                    VALUES(@Id,'CONFIRMED',1,@Actor,SYSDATETIME());
                    INSERT dbo.WH_Inventory(LotNo,UnitType,PartNo,PartName,Qty,ReceivedAt,CreatedAt,UpdatedAt)
                    VALUES(@Code,'PART',@Part,N'PDA defect integration test',1,SYSDATETIME(),SYSDATETIME(),SYSDATETIME());
                    INSERT dbo.PR_ProductionResult(EntryNo,LotID,LineID,ProcessCode,GoodQty,DefectFlag,EntryAt,ProdDate,CreatedBy,CreatedTS)
                    VALUES(@Code,@Id,'T-PDA-FGDEF','IMG',1,0,SYSDATETIME(),CONVERT(date,SYSDATETIME()),@Actor,SYSDATETIME());
                    SELECT @Id;
                    """, conn, seedTx);
                cmd.Parameters.Add("@Code", SqlDbType.VarChar, 28).Value = name;
                cmd.Parameters.Add("@Part", SqlDbType.VarChar, 20).Value = part;
                cmd.Parameters.Add("@Actor", SqlDbType.VarChar, 20).Value = actor;
                ids.Add(Convert.ToInt32(cmd.ExecuteScalar()));
                seedTx.Commit();
            }
            Assert.True(repo.CanRegisterPdaDefect(actor));
            Assert.False(repo.CanRegisterPdaDefect("T-NO-DEFECT-ACCESS"));
            var stock = repo.ScanPdaDefect(names[0]);
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl6Z9sAAAAASUVORK5CYII=");
            var input = new PdaFgDefectRequest(Guid.NewGuid(), stock.LotNo, stock.PartNo, stock.Qty,
                stock.LocationNo, stock.PalletNo, new string('R', 500), png, "image/png", [new(png, "image/png")]);
            var result = repo.RegisterPdaDefect(input, actor, 0);
            Assert.Equal("PENDING", result.Status);
            Assert.Equal(result.DefectId, repo.ScanPdaDefect(names[0]).DefectId);
            Assert.Equal(png, repo.PdaDefectPhoto(result.DefectId)!.Value.Bytes);
            var photos = repo.PdaDefectPhotos(result.DefectId);
            Assert.Equal(2, photos.Count);
            Assert.All(photos, photo => Assert.Equal(png, photo.Bytes));
            Assert.Throws<InvalidOperationException>(() => repo.RegisterPdaDefect(input with { AdditionalPhotos = [] }, actor, 0));
            Assert.Equal(result.DefectId, repo.RegisterPdaDefect(input, actor, 0).DefectId);
            Assert.Throws<InvalidOperationException>(() => repo.RegisterPdaDefect(input with { Reason = "Changed request" }, actor, 0));
            Assert.Throws<InvalidOperationException>(() => repo.RegisterPdaDefect(input with { RequestId = Guid.NewGuid() }, actor, 0));
            using (var cmd = new SqlCommand("""
                SELECT (SELECT COUNT(*) FROM dbo.PR_DefectDetail WHERE LotID=@Id),
                    (SELECT COUNT(*) FROM dbo.WH_Inventory WHERE LotNo=@Code),
                    (SELECT COUNT(*) FROM dbo.WH_InventoryTransaction WHERE LotNo=@Code AND TransactionType='ADJ' AND SourceType='FG_DEFECT_REG'),
                    (SELECT SUM(GoodQty) FROM dbo.PR_ProductionResult WHERE LotID=@Id);
                """, conn))
            {
                cmd.Parameters.Add("@Id", SqlDbType.Int).Value = ids[0];
                cmd.Parameters.Add("@Code", SqlDbType.NVarChar, 50).Value = names[0];
                using var r = cmd.ExecuteReader(); r.Read();
                Assert.Equal(1, r.GetInt32(0)); Assert.Equal(0, r.GetInt32(1)); Assert.Equal(1, r.GetInt32(2)); Assert.Equal(0, r.GetInt32(3));
            }
            CheckQcLists(factory, conn, ids[0], names[0], part, actor, result.DefectId);
            var second = repo.ScanPdaDefect(names[1]);
            var stale = input with { RequestId = Guid.NewGuid(), LotNo = second.LotNo, ExpectedLocation = "STALE-LOCATION" };
            Assert.Throws<InvalidOperationException>(() => repo.RegisterPdaDefect(stale, actor, 0));
            Assert.Equal(1, repo.ScanPdaDefect(names[1]).Qty);
            Assert.Null(repo.ScanPdaDefect(names[1]).DefectId);
            Assert.Throws<UnauthorizedAccessException>(() => repo.RegisterPdaDefect(stale, "T-NO-DEFECT-ACCESS", 0));
            var pass = repo.RegisterPdaDefect(stale with { ExpectedLocation = second.LocationNo }, actor, 0);
            CheckPassedLot(factory, conn, ids[1], second.LotNo, pass.DefectId, actor);
        }
        finally
        {
            foreach (var id in ids)
            {
                using var cmd = new SqlCommand("""
                    SET XACT_ABORT ON; BEGIN TRAN;
                    DELETE A FROM dbo.SYS_AuditLog A WHERE TargetEntity='PR_DefectDetail'
                        AND TargetID IN(SELECT CONVERT(varchar(20),DefectID) FROM dbo.PR_DefectDetail WHERE LotID=@Id);
                    DELETE P FROM dbo.FG_DefectPhotoAttachment P JOIN dbo.PR_DefectDetail D ON D.DefectID=P.DefectID WHERE D.LotID=@Id;
                    DELETE P FROM dbo.FG_DefectPhoto P JOIN dbo.PR_DefectDetail D ON D.DefectID=P.DefectID WHERE D.LotID=@Id;
                    DELETE FROM dbo.PR_DefectDetail WHERE LotID=@Id;
                    DELETE FROM dbo.WH_InventoryTransaction WHERE LotNo=(SELECT LotCode FROM dbo.tbl_Lot WHERE LotID=@Id);
                    DELETE FROM dbo.WH_Inventory WHERE LotNo=(SELECT LotCode FROM dbo.tbl_Lot WHERE LotID=@Id);
                    DELETE FROM dbo.PR_ProductionResult WHERE LotID=@Id;
                    DELETE FROM dbo.PR_ImgLot WHERE LotID=@Id;
                    DELETE FROM dbo.tbl_Lot WHERE LotID=@Id;
                    COMMIT;
                    """, conn);
                cmd.Parameters.Add("@Id", SqlDbType.Int).Value = id;
                cmd.ExecuteNonQuery();
            }
        }
    }

    private static void CheckQcLists(AmesConnectionFactory factory, SqlConnection conn, int lotId,
        string lotNo, string part, string actor, int defectId)
    {
        var qc = new ReworkRepository(factory);
        PdaQcPage Find(PdaQcView view, PdaQcFilter filter = PdaQcFilter.All)
            => qc.ListPdaQcLots(view, filter, lotNo, null, exact: true);
        Assert.Empty(Find(PdaQcView.Rework).Lots);
        var pending = Assert.Single(Find(PdaQcView.Status, PdaQcFilter.Registered).Lots);
        Assert.Equal(defectId, pending.DefectId);
        Assert.True(pending.IsPending);
        Assert.True(pending.HasPhotos);
        Assert.False(pending.IsOverdue);
        Assert.Empty(Find(PdaQcView.Inventory, PdaQcFilter.Registered).Lots);
        string wh, area;
        using (var select = new SqlCommand("""
            SELECT TOP(1) W.CodeValue,A.CodeValue FROM dbo.MD_CodeItem A
            JOIN dbo.MD_CodeItem W ON W.CodeID=A.ParentCodeID AND W.GroupCode='WH_CODE'
            WHERE A.GroupCode='WH_AREA' AND COALESCE(A.Attribute2,'GRID')<>'OPEN'
                AND COALESCE(A.UseFlag,1)=1 AND COALESCE(W.UseFlag,1)=1
                AND NOT EXISTS(SELECT 1 FROM dbo.MD_Line L WHERE L.LotPrefix=A.CodeValue)
            ORDER BY A.CodeValue;
            """, conn))
        using (var reader = select.ExecuteReader())
        {
            Assert.True(reader.Read());
            wh = reader.GetString(0);
            area = reader.GetString(1);
        }

        var warehouse = new WarehouseRepository(factory);
        var grid = warehouse.CreateLocationGrid("QC test", wh, area, 2, 1, 1, "QUARANTINE", actor);
        var qcLocation = WarehouseRepository.PlanLocationGrid(grid.Prefix, 2, 1, 1)[1].Id;
        try
        {
            qc.SetPdaQcLocation(defectId, new(lotNo, null, qcLocation, InitialPlacement: true), actor);
            Assert.Equal(52085, Assert.Throws<SqlException>(() => warehouse.SaveLocationGrid(grid with { Columns = 1 }, actor)).Number);
            CheckPlacedQcLots(qc, conn, lotId, lotNo, part, actor, defectId, qcLocation);
        }
        finally
        {
            using var cleanup = new SqlCommand("""
                UPDATE dbo.PR_DefectDetail SET QcLocationID=NULL WHERE QcLocationID=@Location;
                DELETE dbo.MD_Location WHERE ParentLocationID=@Parent;
                DELETE dbo.MD_Location WHERE LocationID=@Parent;
                """, conn);
            cleanup.Parameters.AddWithValue("@Location", qcLocation);
            cleanup.Parameters.AddWithValue("@Parent", grid.ParentId);
            cleanup.ExecuteNonQuery();
        }
    }

    private static void CheckPlacedQcLots(ReworkRepository qc, SqlConnection conn, int lotId, string lotNo,
        string part, string actor, int defectId, string qcLocation)
    {
        PdaQcPage Find(PdaQcView view, PdaQcFilter filter = PdaQcFilter.All)
            => qc.ListPdaQcLots(view, filter, lotNo, null, exact: true);
        using var invalid = new SqlCommand("SELECT TOP(1) LocationID FROM dbo.MD_Location WHERE LocationLevel=1 ORDER BY LocationID;", conn);
        var parentBarcode = Assert.IsType<string>(invalid.ExecuteScalar());
        Assert.Equal(52742, Assert.Throws<SqlException>(() =>
            qc.SetPdaQcLocation(defectId, new(lotNo, null, parentBarcode, InitialPlacement: true), actor)).Number);
        qc.SetPdaQcLocation(defectId, new(lotNo, null, qcLocation, InitialPlacement: true), actor);
        Assert.Equal(qcLocation, Assert.Single(Find(PdaQcView.Inventory, PdaQcFilter.Registered).Lots).DefectLocationNo);
        Assert.Equal(52741, Assert.Throws<SqlException>(() =>
            qc.SetPdaQcLocation(defectId, new(lotNo, null, qcLocation), actor, checkOnly: true)).Number);
        Assert.Equal(52741, Assert.Throws<SqlException>(() =>
            qc.SetPdaQcLocation(defectId, new(lotNo, "SCRAPPED", qcLocation), actor)).Number);

        using var cmd = new SqlCommand("""
            UPDATE dbo.PR_DefectDetail SET DetectedAt=DATEADD(day,-3,SYSDATETIME()) WHERE DefectID=@Defect;
            """, conn);
        cmd.Parameters.AddWithValue("@Defect", defectId);
        cmd.Parameters.AddWithValue("@LotId", lotId);
        cmd.Parameters.AddWithValue("@Lot", lotNo);
        cmd.Parameters.AddWithValue("@Part", part);
        cmd.Parameters.AddWithValue("@Actor", actor);
        cmd.ExecuteNonQuery();
        Assert.True(Assert.Single(Find(PdaQcView.Status, PdaQcFilter.Overdue).Lots).IsOverdue);
        Assert.Equal(ReworkOutcome.Done, qc.SendPdaQcToRework(defectId, actor));
        Assert.True(Assert.Single(Find(PdaQcView.Rework).Lots).ReworkRequested);
        Assert.Equal(52741, Assert.Throws<SqlException>(() =>
            qc.SetPdaQcLocation(defectId, new(lotNo, null, qcLocation, InitialPlacement: true), actor)).Number);
        Assert.Equal(52741, Assert.Throws<SqlException>(() => qc.PassPdaQc(defectId, actor, null, actor)).Number);

        // Use a fixture for disposition history so replenishment side effects stay out of this list test.
        cmd.CommandText = """
            UPDATE dbo.PR_DefectDetail SET Disposition='REWORKED',DispositionAt=SYSDATETIME() WHERE DefectID=@Defect;
            INSERT dbo.PR_DefectDetail(LotID,ProcessCode,Qty,Disposition,DispositionAt,CreatedBy,CreatedTS)
            VALUES(@LotId,'IMG',1,'REWORKED',SYSDATETIME(),@Actor,SYSDATETIME());
            INSERT dbo.WH_Inventory(LotNo,UnitType,PartNo,Qty,ReceivedAt,CreatedAt,UpdatedAt)
            VALUES(@Lot,'PART',@Part,1,SYSDATETIME(),SYSDATETIME(),SYSDATETIME());
            """;
        cmd.ExecuteNonQuery();
        Assert.Empty(Find(PdaQcView.Rework).Lots);
        Assert.Equal(2, Assert.Single(Find(PdaQcView.Status, PdaQcFilter.ReworkedTwice).Lots).ReworkCount);
        Assert.Empty(Find(PdaQcView.Inventory, PdaQcFilter.Reworked).Lots);
        var reworked = Assert.Single(Find(PdaQcView.Status, PdaQcFilter.Reworked).Lots);
        Assert.Equal(52742, Assert.Throws<SqlException>(() =>
            qc.SetPdaQcLocation(reworked.DefectId, new(lotNo, reworked.Disposition, qcLocation), actor, checkOnly: true)).Number);
        Assert.Empty(Find(PdaQcView.Status, PdaQcFilter.Overdue).Lots);

        cmd.CommandText = """
            DECLARE @FgLocation varchar(50) = (SELECT TOP(1) LocationID FROM dbo.MD_Location
                WHERE LocationType='FG' AND COALESCE(ActiveFlag,1)=1 AND COALESCE(LocationLevel,0)<>1
                    AND NULLIF(LTRIM(RTRIM(LineID)),'') IS NULL ORDER BY LocationID);
            IF @FgLocation IS NULL THROW 50000,'QC fixture requires an active FG location.',1;
            UPDATE dbo.WH_Inventory SET LocationNo=@FgLocation WHERE LotNo=@Lot;
            """;
        cmd.ExecuteNonQuery();
        Assert.Empty(Find(PdaQcView.Inventory).Lots);
        Assert.False(Assert.Single(Find(PdaQcView.Status, PdaQcFilter.Processed).Lots).AwaitingLocation);

        cmd.CommandText = """
            INSERT dbo.PR_DefectDetail(LotID,ProcessCode,Qty,Disposition,DispositionAt,CreatedBy,CreatedTS)
            VALUES(@LotId,'IMG',1,'SCRAPPED',SYSDATETIME(),@Actor,SYSDATETIME());
            DELETE dbo.WH_Inventory WHERE LotNo=@Lot;
            """;
        cmd.ExecuteNonQuery();
        Assert.Empty(Find(PdaQcView.Inventory, PdaQcFilter.Scrapped).Lots);
        var scrapRecord = Assert.Single(Find(PdaQcView.Status, PdaQcFilter.Scrapped).Lots);
        cmd.CommandText = "SELECT TOP(1) LocationID FROM dbo.MD_Location WHERE LocationType='FG' AND LocationLevel=2 AND COALESCE(ActiveFlag,1)=1;";
        var normalLocation = Assert.IsType<string>(cmd.ExecuteScalar());
        Assert.Equal(52742, Assert.Throws<SqlException>(() =>
            qc.SetPdaQcLocation(scrapRecord.DefectId, new(lotNo, "SCRAPPED", normalLocation), actor, checkOnly: true)).Number);
        qc.SetPdaQcLocation(scrapRecord.DefectId, new(lotNo, scrapRecord.Disposition, qcLocation), actor);
        var scrapped = Assert.Single(Find(PdaQcView.Inventory, PdaQcFilter.Scrapped).Lots);
        Assert.Equal("SCRAPPED", scrapped.Disposition);
        Assert.Equal(2, scrapped.ReworkCount);
        qc.SetPdaQcLocation(scrapRecord.DefectId, new(lotNo, scrapRecord.Disposition, null), actor);
        Assert.Empty(Find(PdaQcView.Inventory, PdaQcFilter.Scrapped).Lots);
        Assert.Single(Find(PdaQcView.Status, PdaQcFilter.Scrapped).Lots);
    }

    private static void CheckPassedLot(AmesConnectionFactory factory, SqlConnection conn, int lotId,
        string lotNo, int defectId, string actor)
    {
        var qc = new ReworkRepository(factory);
        Assert.Equal(ReworkOutcome.Done, qc.PassPdaQc(defectId, actor, null, actor));
        Assert.Equal(ReworkOutcome.AlreadyDecided, qc.PassPdaQc(defectId, actor, null, actor));
        var passed = Assert.Single(qc.ListPdaQcLots(PdaQcView.Status, PdaQcFilter.Passed, lotNo, null, exact: true).Lots);
        Assert.True(passed.AwaitingLocation);
        Assert.Equal(0, passed.ReworkCount);

        using var stock = new SqlCommand("""
            SELECT (SELECT SUM(GoodQty) FROM dbo.PR_ProductionResult WHERE LotID=@LotId),
                (SELECT COUNT(*) FROM dbo.PR_ProductionResult WHERE LotID=@LotId AND ProcessCode='RWK'),
                (SELECT LocationNo FROM dbo.WH_Inventory WHERE LotNo=@Lot),
                (SELECT TOP(1) LocationID FROM dbo.MD_Location WHERE LocationLevel=2 AND LocationType='FG'
                    AND COALESCE(ActiveFlag,1)=1 AND NULLIF(LineID,'') IS NULL AND COALESCE(Capacity,0)=0 ORDER BY LocationID);
            """, conn);
        stock.Parameters.AddWithValue("@LotId", lotId);
        stock.Parameters.AddWithValue("@Lot", lotNo);
        string normalLocation;
        using (var reader = stock.ExecuteReader())
        {
            Assert.True(reader.Read());
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal(0, reader.GetInt32(1));
            Assert.True(reader.IsDBNull(2));
            normalLocation = reader.GetString(3);
        }

        var move = new PdaQcLocationRequest(lotNo, "PASSED", normalLocation);
        qc.SetPdaQcLocation(defectId, move, actor, checkOnly: true);
        qc.SetPdaQcLocation(defectId, move, actor);
        qc.SetPdaQcLocation(defectId, move, actor);
        stock.CommandText = "SELECT LocationNo FROM dbo.WH_Inventory WHERE LotNo=@Lot;";
        Assert.Equal(normalLocation, stock.ExecuteScalar());
        Assert.False(Assert.Single(qc.ListPdaQcLots(PdaQcView.Status, PdaQcFilter.Passed, lotNo, null, exact: true).Lots).AwaitingLocation);
    }
}
