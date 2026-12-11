using System.Data;
using System.Text.RegularExpressions;
using AMES.Data.Connection;
using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;
using Xunit;

namespace AMES.Data.Tests;

public sealed class ScmDeliveryCaseTests
{
    [Fact]
    public void Receipt_list_groups_whole_notes_and_keeps_unissued_deliveries_separate()
    {
        var first=new ScmRepository.PortalReceiptLine(1,"D-1","NOTE-1","V-1","Vendor","PO-1",
            "PART-1","Part one","EA",new DateTime(2026,10,5),10,10);
        var documents=ScmRepository.GroupReceiptDocuments([
            first,
            first with { Id=2,Delivery="D-2",Note="note-1",Order="PO-2",Item="PART-2",Unit="G",Quantity=20,Received=0 },
            first with { Id=3,Note="",Delivery="D-3",Received=0 },
            first with { Id=4,Note="",Delivery="D-4" }
        ]);
        Assert.Equal(3,documents.Count);
        var note=documents[0];
        Assert.Equal(2,note.Lines.Count);
        Assert.Equal(2,note.ItemCount);
        Assert.Equal("부분입고",note.ReceiptStatus);
        Assert.Equal(20m,note.Lines.Sum(r=>r.Remaining));
        Assert.Equal(2,note.Lines.GroupBy(r=>r.Unit).Count());
        Assert.Equal("미입고",documents[1].ReceiptStatus);
        Assert.Equal("입고완료",documents[2].ReceiptStatus);
    }

    [SqlServerFact]
    public async Task Prepared_cases_register_ship_and_receive_without_replacing_box_labels()
    {
        // Deliberately isolated: never reads connection settings or touches AMES_DEV.
        var database="AMES_CASE_TEST_"+Guid.NewGuid().ToString("N");
        var server=SqlServerFactAttribute.Settings();
        using var master=new SqlConnection(server.ConnectionString);master.Open();
        using(var cmd=new SqlCommand($"CREATE DATABASE [{database}]",master))cmd.ExecuteNonQuery();
        try
        {
            server.InitialCatalog=database;
            var factory=new AmesConnectionFactory(server.ConnectionString);
            var repo=new ScmRepository(factory);
            void Sql(string sql){using var c=factory.OpenConnection();using var cmd=new SqlCommand(sql,c);cmd.ExecuteNonQuery();}
            int Count(string sql){using var c=factory.OpenConnection();using var cmd=new SqlCommand(sql,c);return Convert.ToInt32(cmd.ExecuteScalar());}
            Dictionary<int,string> Versions(string order)
            {
                using var c=factory.OpenConnection();using var cmd=new SqlCommand("SELECT PoID,ScmRowVersion FROM WH_PurchaseOrder WHERE PoNumber=@N",c);
                cmd.Parameters.AddWithValue("@N",order);using var r=cmd.ExecuteReader();var result=new Dictionary<int,string>();
                while(r.Read())result.Add(r.GetInt32(0),Convert.ToHexString((byte[])r[1]));return result;
            }
            string DeliveryVersion(string number)
            {
                using var c=factory.OpenConnection();using var cmd=new SqlCommand("SELECT Version FROM SCM_Delivery WHERE DeliveryNumber=@N",c);
                cmd.Parameters.AddWithValue("@N",number);return Convert.ToHexString((byte[])cmd.ExecuteScalar()!);
            }
            void Update(string delivery,string order,int po,decimal qty,bool cancel=false,bool ship=false)
                =>repo.UpdateSupplierDelivery(delivery,DateTime.Today,[new(po,qty,"VENDOR-LOT",DateTime.Today)],
                    DeliveryVersion(delivery),Versions(order),"case-user","case-user",cancel,ship);
            var root=new DirectoryInfo(AppContext.BaseDirectory);
            while(root is not null&&!File.Exists(Path.Combine(root.FullName,"dist","migrate_scm_delivery_cases.sql")))root=root.Parent;
            Assert.NotNull(root);
            Sql(File.ReadAllText(Path.Combine(root.FullName,"dist","migrate_wh_local_label_receipt.sql")));
            Sql("""
                CREATE TABLE WH_LocalLabelNumberSequence(NumberDate date PRIMARY KEY,LastNumber int NOT NULL);
                """);
            Sql("""
                CREATE TABLE MD_Vendor(VendorID varchar(20) PRIMARY KEY,VendorName nvarchar(100),ActiveFlag bit);
                CREATE TABLE MD_Item(ItemNo varchar(20) PRIMARY KEY,ItemName nvarchar(200),ItemType varchar(20),DefaultUOM varchar(20),ActiveFlag bit);
                CREATE TABLE tbl_Lot(LotID int IDENTITY PRIMARY KEY,LotCode nvarchar(50),ItemNo varchar(20),
                    RemainingQty decimal(18,3),BatchSize decimal(18,3),ProducedAt datetime2,
                    CurrentLocationID varchar(50),InventoryStatus varchar(20),ModifiedBy varchar(20),ModifiedTS datetime2,WoID int,ProcessCode varchar(20));
                CREATE TABLE SCM_ItemVendor(ItemNo varchar(20),VendorID varchar(20),PackingQty decimal(18,3),ActiveFlag bit,
                    CreatedBy varchar(20),CreatedTS datetime2 DEFAULT SYSDATETIME(),ModifiedBy varchar(20),ModifiedTS datetime2,PRIMARY KEY(ItemNo,VendorID));
                CREATE TABLE SCM_PortalVendorUser(UserID nvarchar(450),VendorID varchar(20),ActiveFlag bit,LockedFlag bit);
                CREATE TABLE SYS_Config(ConfigKey varchar(60) PRIMARY KEY,ConfigValue nvarchar(500),IsActive bit);
                CREATE TABLE WH_PurchaseOrder(PoID int PRIMARY KEY,PoNumber varchar(30),PoLineNo int,VendorID varchar(20),ItemNo varchar(20),UnitCode varchar(20),
                    ReceivedQty decimal(18,3),OrderQty decimal(18,3),Status varchar(20),OrderDate date,DueDate date,SupplierConfirmedAt datetime2,CreatedBy varchar(20),
                    SupplierConfirmedBy varchar(20),SupplierConfirmedUserID nvarchar(450),DeliveryDestination varchar(50),UnitPrice decimal(18,3),Currency varchar(3),
                    ModifiedBy varchar(20),ModifiedTS datetime2,ScmRowVersion rowversion);
                CREATE TABLE SCM_Delivery(DeliveryID int IDENTITY PRIMARY KEY,DeliveryNumber varchar(30) UNIQUE,RequestID uniqueidentifier UNIQUE,
                    VendorID varchar(20),PoNumber varchar(30),DeliveryDate date,Status varchar(20) DEFAULT 'Registered',
                    CreatedTS datetime2 DEFAULT SYSDATETIME(),CreatedBy varchar(20),CreatedUserID nvarchar(450),
                    ModifiedBy varchar(20),ModifiedUserID nvarchar(450),ModifiedTS datetime2,Version rowversion,
                    ShipDate date,ShippedAt datetime2,ShippedBy varchar(20),ShippedUserID nvarchar(450),NoteSnapshot nvarchar(max));
                CREATE TABLE SCM_DeliveryLine(DeliveryLineID int IDENTITY PRIMARY KEY,DeliveryID int,PoID int,
                    Quantity decimal(18,3),ReceivedQty decimal(18,3) DEFAULT 0,PackingQty decimal(18,3),VendorLotNo nvarchar(30),ProductionDate date);
                CREATE TABLE SCM_DeliveryNote(NoteID int IDENTITY PRIMARY KEY,NoteNumber varchar(30),VendorID varchar(20),
                    Snapshot nvarchar(max),IssuedAt datetime2,IssuedBy varchar(20),IssuedUserID nvarchar(450));
                CREATE TABLE SCM_DeliveryNoteDelivery(NoteID int,DeliveryID int UNIQUE);
                CREATE TABLE SCM_DeliveryBox(BoxID bigint IDENTITY PRIMARY KEY,IssuedBoxNumber varchar(64),
                    BoxNumber AS (CONVERT(varchar(64),COALESCE(IssuedBoxNumber,'BOX-'+CONVERT(varchar(20),BoxID)))) PERSISTED,
                    DeliveryLineID int NOT NULL,BoxSeq int,ItemNo varchar(20),ItemName nvarchar(200),UnitCode varchar(20),
                    Quantity decimal(18,3),ActiveFlag bit DEFAULT 1,CreatedTS datetime2 DEFAULT SYSDATETIME(),VoidedTS datetime2);
                CREATE UNIQUE INDEX UX_SCM_DeliveryBox_Number ON SCM_DeliveryBox(BoxNumber);
                CREATE UNIQUE INDEX UX_SCM_DeliveryBox_ActiveSequence ON SCM_DeliveryBox(DeliveryLineID,BoxSeq) WHERE ActiveFlag=1;
                CREATE TABLE SCM_BoxNumberSequence(VendorID varchar(20),NumberDate date,LastNumber int,PRIMARY KEY(VendorID,NumberDate));
                CREATE TABLE MD_Location(LocationID varchar(50),ActiveFlag bit,LocationType varchar(20),Capacity decimal(18,3),AreaCode varchar(20),LocationLevel tinyint DEFAULT 2,LineID varchar(30));
                CREATE TABLE MD_Line(LineID varchar(30),LotPrefix varchar(20));
                CREATE TABLE FG_CustomerReturn(LotNo nvarchar(50),Status varchar(20));
                CREATE TABLE WH_PickSlip(PickSlipID int,ReqLocation varchar(20),CreatedBy varchar(20));
                CREATE TABLE MD_CodeItem(GroupCode varchar(30),CodeValue varchar(30),UseFlag bit);
                INSERT MD_CodeItem VALUES('INV_ADJUST_REASON','COUNT_DIFF',1);
                CREATE TABLE WH_Inventory(LotNo nvarchar(50) PRIMARY KEY,UnitType varchar(10),ParentLotNo nvarchar(50),PalletNo varchar(50),PartNo varchar(50),PartName nvarchar(200),
                    Qty decimal(18,3),LocationNo varchar(50),InvoiceNo nvarchar(100),DeliveryNoteNo nvarchar(60),ReceivedAt datetime2,CreatedAt datetime2,UpdatedAt datetime2);
                CREATE TABLE WH_InventoryTransaction(TransactionID bigint IDENTITY PRIMARY KEY,TransactionTime datetime2 DEFAULT SYSDATETIME(),
                    TransactionType varchar(10),PartNo varchar(50),LocationNo varchar(50),LotNo nvarchar(50),QtyBefore decimal(18,3),QtyChange decimal(18,3),QtyAfter decimal(18,3),
                    ReasonCode varchar(30),SourceType varchar(30),SourceID int,OperatorID nvarchar(450),ApproverID nvarchar(450),Note nvarchar(500),CreatedBy varchar(50),CreatedTS datetime2);
                INSERT MD_Vendor VALUES('V1',N'Vendor One',1),('V2',N'Vendor Two',1);
                INSERT MD_Item(ItemNo,ItemName,ItemType,DefaultUOM,ActiveFlag)
                VALUES('PART-1','Part One','MATERIAL','EA',1),('PART-2','Part Two','MATERIAL','EA',1),('PART-3','Part Three','MATERIAL','EA',1);
                INSERT SCM_ItemVendor(ItemNo,VendorID,PackingQty,ActiveFlag) VALUES('PART-1','V1',4,1),('PART-2','V1',5,1),('PART-3','V2',5,1);
                INSERT SCM_PortalVendorUser VALUES('case-user','V1',1,0),('other-user','V2',1,0);
                INSERT WH_PurchaseOrder(PoID,PoNumber,PoLineNo,VendorID,ItemNo,UnitCode,ReceivedQty,OrderQty,Status,OrderDate,DueDate,SupplierConfirmedAt,DeliveryDestination)
                VALUES(1,'PO-CASE-1',1,'V1','PART-1','EA',0,20,'Open',DATEADD(day,-1,SYSDATETIME()),SYSDATETIME(),SYSDATETIME(),'EOS'),
                      (2,'PO-CASE-2',1,'V1','PART-2','EA',0,10,'Open',DATEADD(day,-1,SYSDATETIME()),SYSDATETIME(),SYSDATETIME(),'EOS'),
                      (3,'PO-CASE-3',1,'V2','PART-3','EA',0,10,'Open',DATEADD(day,-1,SYSDATETIME()),SYSDATETIME(),SYSDATETIME(),'EOS');
                """);
            var migration=File.ReadAllText(Path.Combine(root!.FullName,"dist","migrate_scm_delivery_cases.sql"));
            foreach(var pass in Enumerable.Range(0,2))
                foreach(var batch in Regex.Split(migration,@"(?im)^\s*GO\s*$"))
                    if(!string.IsNullOrWhiteSpace(batch))Sql(batch);

            Assert.Equal(2,repo.ListPurchaseOrders(true,"case-user",confirmedOnly:true).Count);
            Sql("""
                INSERT SYS_Config VALUES('PORTAL_HIDE_PACKING_V1','PART-1, PART-2, PART-3',1),
                    ('PORTAL_HIDE_PO_V1','PO-CASE-1',1);
                """);
            Assert.Equal("PART-2",Assert.Single(repo.ListPortalPackingQuantities("case-user",hideConfiguredItems:true)).ItemNo);
            Assert.Equal("PART-3",Assert.Single(repo.ListPortalPackingQuantities("other-user",hideConfiguredItems:true)).ItemNo);
            Assert.Equal(2,repo.ListPortalPackingQuantities("case-user").Count);
            Sql("""
                INSERT MD_Item(ItemNo,ItemName,ItemType,DefaultUOM,ActiveFlag) VALUES('PART-4','Part Four','MATERIAL','EA',1);
                INSERT WH_PurchaseOrder(PoID,PoNumber,PoLineNo,VendorID,ItemNo,UnitCode,ReceivedQty,OrderQty,Status)
                VALUES(99,'PO-CASE-1',2,'V1','PART-4','EA',0,10,'Open');
                """);
            Assert.Contains(repo.ListPurchaseOrders(true,"case-user",confirmedOnly:true),p=>p.Number=="PO-CASE-1" && p.SupplierConfirmedAt is null);
            var unlinked = repo.ListCaseParts("PO-CASE-1","case-user").Single(p => p.PoID == 99);
            Assert.Equal(2, unlinked.PoLineNo);
            Assert.Equal("Vendor mapping missing", unlinked.Issue);
            Assert.True(unlinked.HasSupplierItemIssue);
            var purchaseLines = repo.ListPurchaseOrders(filter: new(Search: "PO-CASE-1")).Single().Lines;
            Assert.True(purchaseLines.Single(p => p.Item == "PART-1").SupplierItemLinked);
            Assert.False(purchaseLines.Single(p => p.PoID == 99).SupplierItemLinked);
            Sql("UPDATE WH_PurchaseOrder SET ReceivedQty=10 WHERE PoID=99;");
            var importedReceipt = repo.ListPurchaseOrders(filter: new(Search: "PO-CASE-1")).Single().Lines.Single(p => p.PoID == 99);
            Assert.Equal(10m, importedReceipt.Received);
            Sql("UPDATE WH_PurchaseOrder SET ReceivedQty=0 WHERE PoID=99;");
            Assert.DoesNotContain(repo.ListPortalPackingQuantities("case-user",forCreate:true),p=>p.ItemNo=="PART-4");
            Assert.DoesNotContain(repo.ListPortalPackingQuantities("case-user"),p=>p.ItemNo=="PART-4");
            Assert.DoesNotContain(repo.ListPortalPackingQuantities("other-user",forCreate:true),p=>p.ItemNo=="PART-4");
            Assert.False(repo.CreatePortalPackingQuantity("other-user","PART-4","V1",3));
            Assert.Throws<ArgumentOutOfRangeException>(()=>repo.CreatePortalPackingQuantity("case-user","PART-4","V1",0));
            Assert.False(repo.CreatePortalPackingQuantity("case-user","PART-4","V1",3));
            Assert.False(repo.SavePortalPackingQuantity("case-user","PART-4","V1",3,null));
            Assert.Equal(0,Count("SELECT COUNT(*) FROM SCM_ItemVendor WHERE ItemNo='PART-4'"));
            Sql("INSERT SCM_ItemVendor(ItemNo,VendorID,PackingQty,ActiveFlag) VALUES('PART-4','V2',5,1);");
            Assert.False(repo.ListPurchaseOrders(filter: new(Search: "PO-CASE-1")).Single().Lines.Single(p => p.PoID == 99).SupplierItemLinked);
            Sql("INSERT SCM_ItemVendor(ItemNo,VendorID,PackingQty,ActiveFlag) VALUES('PART-4','V1',NULL,1);");
            var missingPack = repo.ListCaseParts("PO-CASE-1","case-user").Single(p => p.PoID == 99);
            Assert.Equal("Packing quantity missing", missingPack.Issue);
            Assert.False(missingPack.HasSupplierItemIssue);
            Assert.True(repo.ListPurchaseOrders(filter: new(Search: "PO-CASE-1")).Single().Lines.Single(p => p.PoID == 99).SupplierItemLinked);
            Sql("UPDATE SCM_ItemVendor SET CreatedTS='20000101' WHERE ItemNo='PART-4';");
            Assert.Equal("PART-4",repo.ListPortalPackingQuantities("case-user")[0].ItemNo);
            Assert.Contains(repo.ListPortalPackingQuantities("case-user",forCreate:true),p=>p.ItemNo=="PART-4");
            Assert.DoesNotContain(repo.ListPortalPackingQuantities("other-user",forCreate:true),p=>p.ItemNo=="PART-4");
            Assert.True(repo.CreatePortalPackingQuantity("case-user","PART-4","V1",3));
            Assert.False(repo.CreatePortalPackingQuantity("case-user","PART-4","V1",4));
            Assert.DoesNotContain(repo.ListPortalPackingQuantities("case-user",forCreate:true),p=>p.ItemNo=="PART-4");
            Assert.Equal(3m,repo.ListPortalPackingQuantities("case-user").Single(p=>p.ItemNo=="PART-4").PackingQty);
            Sql("UPDATE SCM_ItemVendor SET PackingQty=NULL WHERE ItemNo='PART-4';");
            Assert.True(repo.CreatePortalPackingQuantity("case-user","PART-4","V1",5));
            Sql("UPDATE SCM_ItemVendor SET ActiveFlag=0,PackingQty=NULL WHERE ItemNo='PART-4';");
            Assert.False(repo.ListPurchaseOrders(filter: new(Search: "PO-CASE-1")).Single().Lines.Single(p => p.PoID == 99).SupplierItemLinked);
            Assert.False(repo.CreatePortalPackingQuantity("case-user","PART-4","V1",5));
            Assert.DoesNotContain(repo.ListPortalPackingQuantities("case-user"),p=>p.ItemNo=="PART-4");
            Sql("DELETE WH_PurchaseOrder WHERE PoID=99; DELETE SCM_ItemVendor WHERE ItemNo='PART-4'; DELETE MD_Item WHERE ItemNo='PART-4';");
            var casePolicyMigration=File.ReadAllText(Path.Combine(root!.FullName,"dist","migrate_md_item_case_receive.sql"));
            Sql(casePolicyMigration);
            Sql(casePolicyMigration); // Reapplying must preserve existing items and settings.
            Assert.Equal(0,Count("SELECT COUNT(*) FROM MD_Item WHERE ScanRequired=1"));
            Sql("""
                INSERT WH_PurchaseOrder(PoID,PoNumber,PoLineNo,VendorID,ItemNo,UnitCode,ReceivedQty,OrderQty,Status,SupplierConfirmedAt)
                VALUES(99,'PO-MISSING',1,'V1','MISSING-PART','EA',0,10,'Open',SYSDATETIME());
                """);
            Assert.DoesNotContain(repo.ListPortalPackingQuantities("case-user",forCreate:true),p=>p.ItemNo=="MISSING-PART");
            Assert.DoesNotContain(repo.ListPortalPackingQuantities("case-user"),p=>p.ItemNo=="MISSING-PART");
            Assert.False(repo.CreatePortalPackingQuantity("case-user","MISSING-PART","V1",5));
            var missingItem = Assert.Single(repo.ListCaseParts("PO-MISSING","case-user"));
            Assert.Equal("Item master missing", missingItem.Issue);
            Assert.True(missingItem.HasSupplierItemIssue);
            Assert.Empty(repo.ListCaseParts("PO-MISSING","other-user"));
            Assert.False(repo.ListPurchaseOrders(true,"case-user").Single(p=>p.Number=="PO-MISSING").Lines.Single().ItemExists);
            Assert.Throws<InvalidOperationException>(()=>repo.CreatePreparedCase("PO-MISSING",[new(99,5)],"case-user"));
            var missingError=Assert.Throws<SqlException>(()=>repo.ConfirmSupplierOrder("PO-MISSING",Versions("PO-MISSING"),"case-user","case-user"));
            Assert.Contains("Item Master",missingError.Message);
            Assert.False(repo.ConfirmSupplierOrder("PO-CASE-1",Versions("PO-CASE-1"),"case-user","case-user"));
            Sql("DELETE WH_PurchaseOrder WHERE PoID=99;");

            Assert.Throws<InvalidOperationException>(()=>repo.CreatePreparedCase("PO-CASE-1",[new(1,4)],"other-user"));
            Assert.Throws<InvalidOperationException>(()=>repo.CreatePreparedCase("PO-CASE-1",[new(2,4)],"case-user"));
            Assert.Throws<InvalidOperationException>(()=>repo.CreatePreparedCase("PO-CASE-1",[new(1,5)],"case-user"));
            var first=repo.CreatePreparedCase("PO-CASE-1",[new(1,4),new(1,4)],"case-user");
            Assert.Matches("^SHU-[0-9]{8}-000001$",first);
            Assert.Equal(0,Count("SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.SCM_DeliveryCase') AND name='CaseID'"));
            var second=repo.CreatePreparedCase("PO-CASE-1",[new(1,4)],"case-user");
            var rollbackCase=repo.CreatePreparedCase("PO-CASE-2",[new(2,5),new(2,5)],"case-user");
            var originalBoxes=repo.ListDeliveryCases("PO-CASE-1","case-user").SelectMany(c=>c.Boxes).Select(b=>b.Number).Order().ToArray();
            Assert.All(originalBoxes, barcode => Assert.StartsWith("UIT-", barcode));
            Assert.Equal(0,Count("SELECT COUNT(*) FROM SCM_Delivery"));
            Assert.Equal(0,Count("SELECT COUNT(*) FROM SCM_DeliveryNote"));
            Assert.Equal(8,repo.ListCaseParts("PO-CASE-1","case-user").Single().Available);
            Assert.Equal(12,repo.ListCaseParts("PO-CASE-1","case-user").Single().Prepared);
            Assert.Null(repo.GetDeliveryCase(first,"other-user"));
            Assert.Equal("Prepared",repo.GetDeliveryCase(first,"case-user")!.Status);
            Assert.Throws<SqlException>(()=>repo.ReceiveDeliveryCase(first,"LOCAL","case-user",confirmUnscanned:true));
            Assert.Throws<InvalidOperationException>(()=>repo.CreatePreparedCase("PO-CASE-1",[new(1,4),new(1,4),new(1,4)],"case-user"));
            Assert.Throws<ArgumentException>(()=>repo.RegisterSupplierDelivery("PO-CASE-1",DateTime.Today,[new(1,4)],Versions("PO-CASE-1"),Guid.NewGuid(),"case-user","case-user",[]));
            Assert.Throws<InvalidOperationException>(()=>repo.RegisterSupplierDelivery("PO-CASE-1",DateTime.Today,[new(1,11)],Versions("PO-CASE-1"),Guid.NewGuid(),"case-user","case-user",[first,second]));
            Assert.Throws<SqlException>(()=>repo.RegisterSupplierDelivery("PO-CASE-1",DateTime.Today,[new(1,12)],Versions("PO-CASE-1"),Guid.NewGuid(),"case-user","case-user",[first,rollbackCase]));
            var request=Guid.NewGuid();
            var firstDelivery=repo.RegisterSupplierDelivery("PO-CASE-1",DateTime.Today,[new(1,12)],Versions("PO-CASE-1"),request,"case-user","case-user",[first,second]);
            var balance=repo.ListCaseParts("PO-CASE-1","case-user").Single();
            Assert.Equal(20,balance.Ordered);Assert.Equal(12,balance.PendingDelivery);Assert.Equal(0,balance.Prepared);Assert.Equal(8,balance.Available);
            Assert.Equal(firstDelivery,repo.RegisterSupplierDelivery("PO-CASE-1",DateTime.Today,[new(1,12)],Versions("PO-CASE-1"),request,"case-user","case-user",[first,second]));
            Assert.Equal(originalBoxes,repo.ListDeliveryCases("PO-CASE-1","case-user").SelectMany(c=>c.Boxes).Select(b=>b.Number).Order().ToArray());
            Assert.Equal(3,Count("SELECT COUNT(*) FROM SCM_DeliveryBox WHERE PoID=1 AND DeliveryLineID IS NOT NULL"));
            Assert.Throws<SqlException>(()=>repo.RegisterSupplierDelivery("PO-CASE-1",DateTime.Today,[new(1,8)],Versions("PO-CASE-1"),Guid.NewGuid(),"case-user","case-user",[first]));
            Assert.Throws<SqlException>(()=>repo.CancelPreparedCase(first,"case-user"));
            Assert.Throws<InvalidOperationException>(()=>Update(firstDelivery,"PO-CASE-1",1,11));
            Update(firstDelivery,"PO-CASE-1",1,12,cancel:true);
            Assert.Empty(repo.ListDeliveryCases("PO-CASE-1","case-user"));
            Assert.Equal(0,Count("SELECT COUNT(*) FROM SCM_DeliveryBox WHERE PoID=1 AND DeliveryLineID IS NULL AND ActiveFlag=1"));
            Assert.Equal(20,repo.ListCaseParts("PO-CASE-1","case-user").Single().Available);
            var extra=repo.CreatePreparedCase("PO-CASE-1",[new(1,4),new(1,4),new(1,4),new(1,4),new(1,4)],"case-user");
            Assert.Equal(0,repo.ListCaseParts("PO-CASE-1","case-user").Single().Available);
            Assert.Throws<InvalidOperationException>(()=>repo.RegisterSupplierDelivery("PO-CASE-1",DateTime.Today,[new(1,4)],Versions("PO-CASE-1"),Guid.NewGuid(),"case-user","case-user"));
            repo.CancelPreparedCase(extra,"case-user");
            Assert.Null(repo.GetDeliveryCase(extra,"case-user"));
            var parallelCases=await Task.WhenAll(Enumerable.Range(0,2).Select(_=>Task.Run(()=>
            {
                try{return repo.CreatePreparedCase("PO-CASE-1",[new(1,4),new(1,4),new(1,4),new(1,4),new(1,4)],"case-user");}
                catch(InvalidOperationException){return "";}
            })));
            var winner=Assert.Single(parallelCases,n=>n.Length>0);
            Assert.Equal(0,repo.ListCaseParts("PO-CASE-1","case-user").Single().Available);
            repo.CancelPreparedCase(winner,"case-user");
            first=repo.CreatePreparedCase("PO-CASE-1",[new(1,4),new(1,4)],"case-user");
            second=repo.CreatePreparedCase("PO-CASE-1",[new(1,4)],"case-user");
            originalBoxes=repo.ListDeliveryCases("PO-CASE-1","case-user").SelectMany(c=>c.Boxes).Select(b=>b.Number).Order().ToArray();
            var delivery=repo.RegisterSupplierDelivery("PO-CASE-1",DateTime.Today,[new(1,12)],Versions("PO-CASE-1"),Guid.NewGuid(),"case-user","case-user",[first,second]);
            // Changing the packing master must not regenerate already printed box labels on Save.
            Sql("UPDATE SCM_ItemVendor SET PackingQty=2 WHERE ItemNo='PART-1';");
            Update(delivery,"PO-CASE-1",1,12);
            Assert.Equal(originalBoxes,repo.ListDeliveryCases("PO-CASE-1","case-user").SelectMany(c=>c.Boxes).Select(b=>b.Number).Order().ToArray());
            Assert.False(repo.GetDeliveryCase(first,"case-user")!.ReadyToReceive);
            Assert.Null(Assert.Single(repo.ListNoteDeliveries("case-user"),x=>x.Number==delivery).NoteNumber);
            Assert.Empty(repo.ListNoteDeliveries("other-user"));
            var note=repo.IssueDeliveryNote([delivery],"case-user","case-user");
            Assert.Equal(DateTime.Today,note.ShipDate);
            Assert.Equal(1,Count($"SELECT COUNT(*) FROM SCM_Delivery WHERE DeliveryNumber='{delivery}' AND Status='Registered' AND ShipDate IS NULL AND ShippedAt IS NULL"));
            Assert.False(repo.GetDeliveryCase(first,"case-user")!.ReadyToReceive);
            Assert.Throws<SqlException>(()=>repo.ReceiveDeliveryCase(first,"LOCAL","case-user",confirmUnscanned:true));
            Assert.Throws<InvalidOperationException>(()=>repo.IssueDeliveryNote([delivery],"other-user","other-user"));
            Assert.Throws<InvalidOperationException>(()=>Update(delivery,"PO-CASE-1",1,12));
            Assert.Equal(note.Number,repo.GetDeliveryNote(note.Number,"case-user")!.Number);
            Update(delivery,"PO-CASE-1",1,12,ship:true);
            Assert.Equal(note.Number,Assert.Single(repo.ListNoteDeliveries("case-user"),x=>x.Number==delivery).NoteNumber);
            Assert.Equal(note.Number,repo.IssueDeliveryNote([delivery],"case-user","case-user").Number);
            Assert.Equal(1,Count("SELECT COUNT(*) FROM SCM_DeliveryNote"));
            Assert.Equal(note.Number,repo.GetDeliveryCase(first,"case-user")!.NoteNumber);
            Assert.True(repo.GetDeliveryCase(first,"case-user")!.ReadyToReceive);
            Assert.Throws<InvalidOperationException>(()=>Update(delivery,"PO-CASE-1",1,12,cancel:true));

            var box=repo.GetDeliveryCase(first,"case-user")!.Boxes[0].Number;
            void ReceiveBox()
            {
                using var c=factory.OpenConnection();
                using var tx=c.BeginTransaction();
                using var cmd=new SqlCommand(PdaWarehouseSql.InboundReceive,c,tx);
                cmd.Parameters.Add("@ReceiveMode",SqlDbType.NVarChar,10).Value="LOCAL";
                cmd.Parameters.Add("@LotBarcode",SqlDbType.NVarChar,50).Value=box;
                cmd.Parameters.Add("@LocationId",SqlDbType.NVarChar,50).Value=DBNull.Value;
                cmd.Parameters.Add("@UserId",SqlDbType.VarChar,20).Value="case-user";
                cmd.Parameters.Add("@SimulateFailure",SqlDbType.Bit).Value=false;
                cmd.ExecuteNonQuery();ScmRepository.LinkReceivedCase(c,tx,box);tx.Commit();
            }
            ReceiveBox();
            Sql($"UPDATE WH_Inventory SET Qty=0 WHERE LotNo='{box}';");
            Assert.Equal(1,repo.ReceiveDeliveryCase(first,"CKD","case-user"));
            Assert.Throws<InvalidOperationException>(()=>repo.ReceiveDeliveryCase(first,"LOCAL","case-user"));
            Assert.Equal(1,repo.ReceiveDeliveryCase(second,"LOCAL","case-user"));
            Assert.Equal(12,Count("SELECT ReceivedQty FROM WH_PurchaseOrder WHERE PoID=1"));
            Assert.Equal(note.Number,Assert.Single(repo.ListNoteDeliveries("case-user"),x=>x.Number==delivery).NoteNumber);
            Assert.Equal(3,Count("SELECT COUNT(*) FROM WH_InventoryTransaction"));
            Assert.Equal(0,Count($"SELECT Qty FROM WH_Inventory WHERE LotNo='{first}'"));
            Assert.Equal(2,Count($"SELECT COUNT(*) FROM WH_Inventory WHERE ParentLotNo='{first}' AND PalletNo='{first}'"));
            Sql($"UPDATE WH_Inventory SET Qty=(SELECT Quantity FROM SCM_DeliveryBox WHERE BoxNumber='{box}') WHERE LotNo='{box}';");
            var originalBoxQty=Count($"SELECT Qty FROM WH_Inventory WHERE LotNo='{box}'");
            Assert.True(originalBoxQty>1);
            Sql($"""
                UPDATE WH_Inventory SET Qty={originalBoxQty-1} WHERE LotNo='{box}';
                INSERT WH_InventoryTransaction(TransactionType,PartNo,LotNo,QtyBefore,QtyChange,QtyAfter,ReasonCode)
                SELECT 'ADJ',PartNo,LotNo,{originalBoxQty},-1,{originalBoxQty-1},'COUNT_DIFF' FROM WH_Inventory WHERE LotNo='{box}';
                """);
            using(var c=factory.OpenConnection())
            using(var cancel=new SqlCommand(PdaWarehouseSql.InboundCancel,c))
            {
                cancel.Parameters.Add("@ReceiveMode",SqlDbType.NVarChar,10).Value="LOCAL";
                cancel.Parameters.Add("@LotBarcode",SqlDbType.NVarChar,50).Value=box;
                cancel.Parameters.Add("@UserId",SqlDbType.VarChar,20).Value="case-user";
                cancel.ExecuteNonQuery();
            }
            Assert.Equal(12-originalBoxQty,Count("SELECT ReceivedQty FROM WH_PurchaseOrder WHERE PoID=1"));
            Assert.Equal(12-originalBoxQty,Count("SELECT SUM(ReceivedQty) FROM SCM_DeliveryLine WHERE PoID=1"));
            Assert.Equal(originalBoxQty-1,Count($"SELECT -QtyChange FROM WH_InventoryTransaction WHERE LotNo='{box}' AND ReasonCode='INBOUND_CANCEL'"));
            // Reproduce the zero row retained by legacy cancellation, without removing the cancellation history.
            Sql($"""
                INSERT WH_Inventory(LotNo,UnitType,PartNo,PartName,Qty,InvoiceNo,DeliveryNoteNo,ReceivedAt,CreatedAt,UpdatedAt)
                SELECT BoxNumber,'BOX',ItemNo,ItemName,0,'PO-CASE-1','{note.Number}',SYSDATETIME(),SYSDATETIME(),SYSDATETIME()
                FROM SCM_DeliveryBox WHERE BoxNumber='{box}';
                """);
            ReceiveBox();
            Assert.Equal(1,Count($"SELECT COUNT(*) FROM WH_Inventory WHERE LotNo='{box}'"));
            Assert.Equal(originalBoxQty,Count($"SELECT Qty FROM WH_Inventory WHERE LotNo='{box}'"));
            Assert.Equal(12,Count("SELECT ReceivedQty FROM WH_PurchaseOrder WHERE PoID=1"));
            Assert.Equal(12,Count("SELECT SUM(ReceivedQty) FROM SCM_DeliveryLine WHERE PoID=1"));
            Assert.Throws<SqlException>(ReceiveBox);
            Sql($"UPDATE WH_Inventory SET Qty=0 WHERE LotNo='{box}';");
            Assert.Throws<SqlException>(ReceiveBox); // Consumption/adjustment to zero is not cancellation.
            Sql($"UPDATE WH_Inventory SET Qty={originalBoxQty} WHERE LotNo='{box}';");
            var otherDelivery=repo.RegisterSupplierDelivery("PO-CASE-2",DateTime.Today,[new(2,10)],Versions("PO-CASE-2"),Guid.NewGuid(),"case-user","case-user",[rollbackCase]);
            Update(otherDelivery,"PO-CASE-2",2,10,ship:true);
            var fullyAllocated=repo.ListCaseParts("PO-CASE-2","case-user").Single();
            Assert.Equal(0,fullyAllocated.Available);Assert.Equal(0,fullyAllocated.Received);Assert.Equal(10,fullyAllocated.PendingDelivery);
            repo.IssueDeliveryNote([otherDelivery],"case-user","case-user");
            Sql("UPDATE SCM_DeliveryLine SET Quantity=6 WHERE PoID=2;");
            var beforeFailedReceipt=Count("SELECT COUNT(*) FROM WH_InventoryTransaction");
            Assert.Throws<SqlException>(()=>repo.ReceiveDeliveryCase(rollbackCase,"LOCAL","case-user",confirmUnscanned:true));
            Assert.Equal(0,Count("SELECT ReceivedQty FROM WH_PurchaseOrder WHERE PoID=2"));
            Assert.Equal(0,Count("SELECT COUNT(*) FROM WH_Inventory WHERE PartNo='PART-2'"));
            Assert.Equal(beforeFailedReceipt,Count("SELECT COUNT(*) FROM WH_InventoryTransaction"));
            Sql("UPDATE SCM_DeliveryLine SET Quantity=10 WHERE PoID=2;");
            var results=await Task.WhenAll(Enumerable.Range(0,2).Select(_=>Task.Run(()=>
            {
                try{return repo.ReceiveDeliveryCase(rollbackCase,"LOCAL","case-user");}
                catch(InvalidOperationException){return 0;}
            })));
            Assert.Equal(2,results.Sum());
            Assert.Equal(10,Count("SELECT ReceivedQty FROM WH_PurchaseOrder WHERE PoID=2"));
            Assert.Equal(beforeFailedReceipt+2,Count("SELECT COUNT(*) FROM WH_InventoryTransaction"));
            // Preserve the existing non-CASE registration path and its box labels.
            var legacy=repo.RegisterSupplierDelivery("PO-CASE-3",DateTime.Today,[new(3,4)],
                Versions("PO-CASE-3"),Guid.NewGuid(),"other-user","other-user");
            var legacyLabels=repo.ListDeliveryBoxes(legacy,"other-user").Select(b=>b.Number).ToArray();
            Assert.Single(legacyLabels);
            repo.UpdateSupplierDelivery(legacy,DateTime.Today,[new(3,4)],DeliveryVersion(legacy),Versions("PO-CASE-3"),"other-user","other-user");
            Assert.Equal(legacyLabels,repo.ListDeliveryBoxes(legacy,"other-user").Select(b=>b.Number).ToArray());
            // Draft cases are persisted only with a successful delivery, all in one transaction.
            var casesBefore=Count("SELECT COUNT(*) FROM SCM_DeliveryCase");
            var boxesBefore=Count("SELECT COUNT(*) FROM SCM_DeliveryBox");
            IReadOnlyList<IReadOnlyList<ScmRepository.CaseBoxInput>> draftCases=[[new(3,2)],[new(3,3)]];
            Assert.Throws<InvalidOperationException>(()=>repo.RegisterSupplierDelivery("PO-CASE-3",DateTime.Today,[new(3,4)],
                Versions("PO-CASE-3"),Guid.NewGuid(),"other-user","other-user",draftCases:draftCases));
            Assert.Equal(casesBefore,Count("SELECT COUNT(*) FROM SCM_DeliveryCase"));
            Assert.Equal(boxesBefore,Count("SELECT COUNT(*) FROM SCM_DeliveryBox"));
            Assert.Throws<InvalidOperationException>(()=>repo.RegisterSupplierDelivery("PO-CASE-3",DateTime.Today,[new(3,7)],
                Versions("PO-CASE-3"),Guid.NewGuid(),"other-user","other-user",draftCases:[[new(3,2)],[new(3,5)]]));
            Assert.Equal(casesBefore,Count("SELECT COUNT(*) FROM SCM_DeliveryCase"));
            Assert.Equal(boxesBefore,Count("SELECT COUNT(*) FROM SCM_DeliveryBox"));
            var draftRequest=Guid.NewGuid();
            var draftDelivery=repo.RegisterSupplierDelivery("PO-CASE-3",DateTime.Today,[new(3,5)],
                Versions("PO-CASE-3"),draftRequest,"other-user","other-user",draftCases:draftCases);
            Assert.Equal(2,repo.ListDeliveryCases("PO-CASE-3","other-user").Count(c=>c.Delivery==draftDelivery));
            Assert.Equal(casesBefore+2,Count("SELECT COUNT(*) FROM SCM_DeliveryCase"));
            Assert.Equal(boxesBefore+2,Count("SELECT COUNT(*) FROM SCM_DeliveryBox"));
            Assert.Equal(draftDelivery,repo.RegisterSupplierDelivery("PO-CASE-3",DateTime.Today,[new(3,5)],
                Versions("PO-CASE-3"),draftRequest,"other-user","other-user",draftCases:draftCases));
            Assert.Equal(casesBefore+2,Count("SELECT COUNT(*) FROM SCM_DeliveryCase"));
            Assert.Equal(0,Count($"SELECT COUNT(*) FROM SCM_DeliveryBox b JOIN SCM_DeliveryCase k ON k.CaseNo=b.CaseNo JOIN SCM_Delivery d ON d.DeliveryID=k.DeliveryID WHERE d.DeliveryNumber='{draftDelivery}' AND b.DeliveryLineID IS NULL"));
            var cancelledNote=repo.IssueDeliveryNote([draftDelivery],"other-user","other-user");
            Assert.Equal(cancelledNote.Number,repo.IssueDeliveryNote([draftDelivery],"other-user","other-user").Number);
            repo.UpdateSupplierDelivery(draftDelivery,DateTime.Today,[new(3,5)],DeliveryVersion(draftDelivery),Versions("PO-CASE-3"),"other-user","other-user",cancel:true);
            Assert.Contains(repo.ListNoteDeliveries("other-user"),n=>n.Number==draftDelivery && n.NoteNumber==cancelledNote.Number);
            Assert.Throws<InvalidOperationException>(()=>repo.IssueDeliveryNote([draftDelivery],"other-user","other-user"));
            Assert.Throws<SqlException>(()=>repo.GetDeliveryNote(cancelledNote.Number,"other-user"));
            // Mixed-PO cases remain prepared across reloads and are assigned atomically to one note.
            Sql("""
                INSERT WH_PurchaseOrder(PoID,PoNumber,PoLineNo,VendorID,ItemNo,UnitCode,ReceivedQty,OrderQty,Status,OrderDate,DueDate,SupplierConfirmedAt,DeliveryDestination)
                VALUES(4,'PO-MIX-1',1,'V1','PART-1','EA',0,20,'Open',DATEADD(day,-1,SYSDATETIME()),SYSDATETIME(),SYSDATETIME(),'EOS'),
                      (5,'PO-MIX-2',1,'V1','PART-2','EA',0,20,'Open',DATEADD(day,-1,SYSDATETIME()),SYSDATETIME(),SYSDATETIME(),'EOS'),
                      (6,'PO-MIX-3',1,'V1','PART-2','EA',0,20,'Open',DATEADD(day,-1,SYSDATETIME()),SYSDATETIME(),SYSDATETIME(),'OTHER');
                """);
            Assert.Throws<InvalidOperationException>(()=>repo.CreatePreparedCase(["PO-MIX-1","PO-MIX-3"],[new(4,2),new(6,5)],"case-user"));
            Assert.Throws<InvalidOperationException>(()=>repo.CreatePreparedCase(["PO-MIX-1","PO-CASE-3"],[new(4,2),new(3,1)],"case-user"));
            var mixed=repo.CreatePreparedCase(["PO-MIX-1","PO-MIX-2"],[new(4,2),new(5,5)],"case-user");
            var mixedBoxes=repo.GetDeliveryCase(mixed,"case-user")!.Boxes.Select(b=>b.Number).ToArray();
            Assert.Equal(2,repo.GetDeliveryCase(mixed,"case-user")!.Boxes.Select(b=>b.Order).Distinct().Count());
            Assert.Contains(repo.ListDeliveryCases("PO-MIX-1","case-user"),k=>k.Number==mixed);
            Assert.Contains(repo.ListDeliveryCases("PO-MIX-2","case-user"),k=>k.Number==mixed);
            Assert.Equal(18,repo.ListCaseParts("PO-MIX-1","case-user").Single().Available);
            Assert.Equal(15,repo.ListCaseParts("PO-MIX-2","case-user").Single().Available);
            var removed=repo.CreatePreparedCase(["PO-MIX-1","PO-MIX-2"],[new(4,2),new(5,5)],"case-user");
            repo.CancelPreparedCase(removed,"case-user");
            Assert.Null(repo.GetDeliveryCase(removed,"case-user"));
            var differentDestination=repo.CreatePreparedCase("PO-MIX-3",[new(6,5)],"case-user");
            Assert.Throws<InvalidOperationException>(()=>repo.CreateDeliveryNoteFromCases([mixed,differentDestination],DateTime.Today,"case-user","case-user"));
            Assert.Throws<InvalidOperationException>(()=>repo.CreateDeliveryNoteFromCases([mixed],DateTime.Today,"other-user","other-user"));
            // A later PO failure must roll back all earlier delivery registrations.
            Sql("UPDATE WH_PurchaseOrder SET SupplierConfirmedAt=NULL WHERE PoID=5;");
            Assert.NotEmpty(repo.ListCaseParts("PO-MIX-2","case-user"));
            Sql("UPDATE WH_PurchaseOrder SET Status='Draft' WHERE PoID=5;");
            Assert.Empty(repo.ListCaseParts("PO-MIX-2","case-user"));
            Assert.Throws<InvalidOperationException>(()=>repo.CreatePreparedCase("PO-MIX-2",[new(5,5)],"case-user"));
            var beforeMixed=Count("SELECT COUNT(*) FROM SCM_Delivery");
            Assert.Throws<InvalidOperationException>(()=>repo.CreateDeliveryNoteFromCases([mixed],DateTime.Today,"case-user","case-user"));
            Assert.Equal(beforeMixed,Count("SELECT COUNT(*) FROM SCM_Delivery"));
            Assert.Equal("Prepared",repo.GetDeliveryCase(mixed,"case-user")!.Status);
            Sql("UPDATE WH_PurchaseOrder SET Status='Open' WHERE PoID=5;");
            var additional=repo.CreatePreparedCase("PO-MIX-1",[new(4,2)],"case-user");
            var mixedNote=repo.CreateDeliveryNoteFromCases([mixed,additional],DateTime.Today,"case-user","case-user");
            Assert.Equal(2,mixedNote.Lines.Select(l=>l.OrderNumber).Distinct().Count());
            Assert.Equal(9,mixedNote.Lines.Sum(l=>l.Quantity));
            Assert.Equal(mixedNote.Number,repo.CreateDeliveryNoteFromCases([mixed,additional],DateTime.Today,"case-user","case-user").Number);
            Assert.Throws<InvalidOperationException>(()=>repo.CreateDeliveryNoteFromCases([mixed],DateTime.Today,"case-user","case-user"));
            Assert.Equal(mixedBoxes,repo.GetDeliveryCase(mixed,"case-user")!.Boxes.Select(b=>b.Number).ToArray());
            Assert.Equal("Shipped",repo.GetDeliveryCase(mixed,"case-user")!.Status);
            Assert.Throws<SqlException>(()=>repo.CancelPreparedCase(mixed,"case-user"));
            foreach(var line in mixedNote.Lines)
            {
                Assert.Contains(repo.ListDeliveryCases(null,"case-user",delivery:line.DeliveryNumber),k=>k.Number==mixed);
                Assert.Throws<InvalidOperationException>(()=>Update(line.DeliveryNumber,line.OrderNumber,line.PoID,line.Quantity,cancel:true));
                Assert.Equal(1,Count($"SELECT COUNT(*) FROM SCM_Delivery WHERE DeliveryNumber='{line.DeliveryNumber}' AND Status='Shipped' AND ShipDate=CONVERT(date,ShippedAt) AND ShippedBy='case-user' AND ShippedUserID='case-user'"));
            }
            Assert.True(repo.GetDeliveryCase(mixed,"case-user")!.ReadyToReceive);
            Sql("UPDATE MD_Item SET ScanRequired=1 WHERE ItemNo='PART-1';");
            var beforePolicyCheck=Count("SELECT COUNT(*) FROM WH_Inventory");
            Assert.Throws<InvalidOperationException>(()=>repo.ReceiveDeliveryCase(mixed,"LOCAL","case-user"));
            Assert.Throws<InvalidOperationException>(()=>repo.ReceiveDeliveryCase(mixed,"LOCAL","case-user",["WRONG-BOX"]));
            Assert.Equal(beforePolicyCheck,Count("SELECT COUNT(*) FROM WH_Inventory"));
            Assert.Equal(2,repo.ReceiveDeliveryCase(mixed,"LOCAL","case-user",mixedBoxes));
            Assert.Throws<InvalidOperationException>(()=>repo.ReceiveDeliveryCase(mixed,"LOCAL","case-user",confirmUnscanned:true));
            Assert.Equal(2,Count("SELECT ReceivedQty FROM WH_PurchaseOrder WHERE PoID=4"));
            Assert.Equal(5,Count("SELECT ReceivedQty FROM WH_PurchaseOrder WHERE PoID=5"));
            Assert.Equal(2,Count($"SELECT COUNT(*) FROM WH_Inventory WHERE ParentLotNo='{mixed}' AND DeliveryNoteNo='{mixedNote.Number}'"));
            Sql("DELETE MD_Item WHERE ItemNo='PART-3';");
            var removedItem = Assert.Single(repo.ListCaseParts("PO-CASE-3","other-user"));
            Assert.True(removedItem.HasSupplierItemIssue);
            Assert.Equal("PART-3", removedItem.Item);
            // Exercise the same parameterized batch used by the PDA and read its history through the portal.
            var adjustedBox=repo.GetDeliveryCase(mixed,"case-user")!.Boxes.First(b=>b.Item=="PART-1").Number;
            var receiptsBeforeAdjust=repo.ListPortalReceiptResults("case-user").Select(r=>(r.Id,r.Received,r.Remaining)).ToArray();
            using(var c=factory.OpenConnection())
            using(var cmd=new SqlCommand(PdaWarehouseSql.AdjustSave,c))
            {
                cmd.Parameters.Add("@ScanText",SqlDbType.NVarChar,100).Value=adjustedBox;
                cmd.Parameters.Add("@DeltaQty",SqlDbType.Decimal).Value=-1m;
                cmd.Parameters.Add("@ReasonCode",SqlDbType.NVarChar,30).Value="COUNT_DIFF";
                cmd.Parameters.Add("@ReasonNote",SqlDbType.NVarChar,500).Value="One unit short";
                cmd.Parameters.Add("@UserId",SqlDbType.VarChar,20).Value="tester";
                cmd.Parameters.Add("@SimulateFailure",SqlDbType.Bit).Value=false;
                cmd.ExecuteNonQuery();
            }
            List<ScmRepository.PortalDiscrepancy> AdjustedDiscrepancies()=>repo.ListPortalDeliveryDiscrepancies("case-user").Where(d=>d.Lot==adjustedBox).ToList();
            var discrepancy=Assert.Single(AdjustedDiscrepancies());
            Assert.Equal(adjustedBox,discrepancy.Lot);Assert.Equal(mixedNote.Number,discrepancy.Note);
            Assert.Equal("PART-1",discrepancy.Item);Assert.Equal(2m,discrepancy.Before);Assert.Equal(-1m,discrepancy.Change);Assert.Equal(1m,discrepancy.After);
            Assert.Equal("COUNT_DIFF",discrepancy.Reason);Assert.Equal("One unit short",discrepancy.Comment);
            Assert.Empty(repo.ListPortalDeliveryDiscrepancies("other-user"));
            Assert.DoesNotContain(repo.ListPortalDeliveryDiscrepancies("case-user",delivery),d=>d.Lot==adjustedBox); // same part, different delivery
            Assert.Single(repo.ListPortalDeliveryDiscrepancies("case-user",discrepancy.Delivery));
            void AdjustBox(bool fail)
            {
                using var c=factory.OpenConnection();
                using var cmd=new SqlCommand(PdaWarehouseSql.AdjustSave,c);
                cmd.Parameters.Add("@ScanText",SqlDbType.NVarChar,100).Value=adjustedBox;
                cmd.Parameters.AddWithValue("@DeltaQty",1m);
                cmd.Parameters.Add("@ReasonCode",SqlDbType.NVarChar,30).Value="COUNT_DIFF";
                cmd.Parameters.Add("@ReasonNote",SqlDbType.NVarChar,500).Value=DBNull.Value;
                cmd.Parameters.Add("@UserId",SqlDbType.VarChar,20).Value="tester";
                cmd.Parameters.Add("@SimulateFailure",SqlDbType.Bit).Value=fail;
                cmd.ExecuteNonQuery();
            }
            Assert.Throws<SqlException>(()=>AdjustBox(true));
            Assert.Single(AdjustedDiscrepancies());
            AdjustBox(false);
            Assert.Equal(2,AdjustedDiscrepancies().Count);
            Assert.Equal(receiptsBeforeAdjust,repo.ListPortalReceiptResults("case-user").Select(r=>(r.Id,r.Received,r.Remaining)).ToArray());
            Assert.Equal(2,Count("SELECT ReceivedQty FROM WH_PurchaseOrder WHERE PoID=4"));
            Assert.Equal(2,Count("SELECT SUM(ReceivedQty) FROM SCM_DeliveryLine WHERE PoID=4"));
            Sql($"DELETE WH_Inventory WHERE LotNo='{adjustedBox}';");
            Assert.Equal(2,AdjustedDiscrepancies().Count); // historical link survives stock removal
            // The unified wizard persists no partial cases when any draft fails.
            var beforeDraftCases=Count("SELECT COUNT(*) FROM SCM_DeliveryCase");
            var beforeDraftBoxes=Count("SELECT COUNT(*) FROM SCM_DeliveryBox");
            var beforeDraftDeliveries=Count("SELECT COUNT(*) FROM SCM_Delivery");
            Assert.Throws<InvalidOperationException>(()=>repo.CreateDeliveryNoteFromDraftCases(
                [new(["PO-MIX-1"],[new(4,2)]),new(["PO-MIX-3"],[new(6,5)])],DateTime.Today,"case-user","case-user"));
            Assert.Equal(beforeDraftCases,Count("SELECT COUNT(*) FROM SCM_DeliveryCase"));
            Assert.Equal(beforeDraftBoxes,Count("SELECT COUNT(*) FROM SCM_DeliveryBox"));
            Assert.Equal(beforeDraftDeliveries,Count("SELECT COUNT(*) FROM SCM_Delivery"));
            Assert.Throws<InvalidOperationException>(()=>repo.CreateDeliveryNoteFromDraftCases(
                [new(["PO-MIX-1"],Enumerable.Range(0,9).Select(_=>new ScmRepository.CaseBoxInput(4,2)).ToArray())],DateTime.Today,"case-user","case-user"));
            Assert.Equal(beforeDraftCases,Count("SELECT COUNT(*) FROM SCM_DeliveryCase"));
            Assert.Throws<InvalidOperationException>(()=>repo.CreateDeliveryNoteFromDraftCases(
                [new(["PO-MIX-1"],[new(4,2)])],DateTime.Today,"other-user","other-user"));
            var draftNote=repo.CreateDeliveryNoteFromDraftCases(
                [new(["PO-MIX-1"],[new(4,2)]),new(["PO-MIX-2"],[new(5,5)])],DateTime.Today,"case-user","case-user");
            Assert.Equal(7,draftNote.Lines.Sum(l=>l.Quantity));
            Assert.Equal(2,repo.ListDeliveryCases(null,"case-user").Count(c=>c.NoteNumber==draftNote.Number));
            Assert.Equal(beforeDraftCases+2,Count("SELECT COUNT(*) FROM SCM_DeliveryCase"));
            Sql("""
                INSERT WH_PurchaseOrder(PoID,PoNumber,PoLineNo,VendorID,ItemNo,UnitCode,ReceivedQty,OrderQty,Status,OrderDate,DueDate,SupplierConfirmedAt,DeliveryDestination)
                VALUES(7,'PO-LOOSE',1,'V1','PART-1','EA',0,10,'Open',DATEADD(day,-1,SYSDATETIME()),SYSDATETIME(),SYSDATETIME(),'EOS');
                """);
            var looseNote=repo.CreateDeliveryNoteFromDraftCases(
                [new(["PO-LOOSE"],[new(7,2)])],DateTime.Today.AddDays(2),"case-user","case-user",
                [new("PO-LOOSE",7,2,false),new("PO-LOOSE",7,1,true)]);
            Assert.Equal(5m,looseNote.Lines.Sum(l=>l.Quantity));
            var looseDeliveries=repo.ListNoteDeliveries("case-user").Where(d=>d.NoteNumber==looseNote.Number).ToArray();
            Assert.Equal(2,looseDeliveries.Length);
            var looseLabels=looseDeliveries.SelectMany(d=>repo.ListDeliveryBoxes(d.Number,"case-user")).ToArray();
            Assert.All(looseLabels,b=>Assert.StartsWith("UIT-",b.Number));
            var shipment=repo.ListSupplierDeliveries(true,"case-user").Where(d=>looseDeliveries.Any(n=>n.Number==d.Number))
                .GroupBy(d=>d.Number).OrderBy(g=>g.Key,StringComparer.OrdinalIgnoreCase)
                .Select(g=>new ScmRepository.ShipmentDelivery(g.Key,g.First().OrderNumber,g.First().Version,
                    g.Select(d=>new ScmRepository.DeliveryInput(d.PoID,d.Quantity,d.VendorLotNo,d.ProductionDate)).ToArray())).ToArray();
            var shipmentVersions=new Dictionary<string,IReadOnlyDictionary<int,string>> { ["PO-LOOSE"]=Versions("PO-LOOSE") };
            var staleShipment=shipment.ToArray();staleShipment[^1]=staleShipment[^1] with {Version="STALE"};
            Assert.Throws<InvalidOperationException>(()=>repo.ConfirmSupplierShipment(staleShipment,DateTime.Today,shipmentVersions,"case-user","case-user"));
            Assert.Throws<InvalidOperationException>(()=>repo.ConfirmSupplierShipment(shipment,DateTime.Today,shipmentVersions,"case-user","case-user"));
            Assert.All(repo.ListSupplierDeliveries(true,"case-user").Where(d=>looseDeliveries.Any(n=>n.Number==d.Number)),d=>
            {
                Assert.Equal("Shipped",d.Status);
                Assert.Equal(looseNote.IssuedAt.Date,d.ShipDate);
                Assert.NotNull(d.ShippedAt);
                Assert.Equal("case-user",d.ShippedBy);
                Assert.Equal(DateTime.Today.AddDays(2),d.Date);
            });
            Assert.Equal(looseNote.IssuedAt.Date,looseNote.ShipDate);
            Assert.Equal(3,looseLabels.Length);
            var partOnly=repo.CreateDeliveryNoteFromDraftCases([],DateTime.Today,"case-user","case-user",
                [new("PO-LOOSE",7,1,true)]);
            Assert.Single(partOnly.Lines);
            Assert.StartsWith("UIT-",Assert.Single(repo.ListDeliveryBoxes(
                Assert.Single(repo.ListNoteDeliveries("case-user").Where(d=>d.NoteNumber==partOnly.Number)).Number,"case-user")).Number);
            Assert.Throws<InvalidOperationException>(()=>repo.CreateDeliveryNoteFromDraftCases([],DateTime.Today,"case-user","case-user",
                [new("PO-LOOSE",7,5,false)]));
            var caseCount=Count("SELECT COUNT(*) FROM SCM_DeliveryCase");
            var unitOnly=repo.CreateDeliveryNoteFromDraftCases([],DateTime.Today,"case-user","case-user",
                [new("PO-LOOSE",7,2,false),new("PO-LOOSE",7,1,false)]);
            Assert.Equal(3m,Assert.Single(unitOnly.Lines).Quantity);
            var unitDelivery=Assert.Single(repo.ListNoteDeliveries("case-user"),d=>d.NoteNumber==unitOnly.Number);
            using(var configConnection=factory.OpenConnection())
            using(var config=configConnection.CreateCommand())
            {
                config.CommandText="INSERT dbo.SYS_Config VALUES('PORTAL_HIDE_DELIVERY_V1',@Delivery,1)";
                config.Parameters.Add("@Delivery",SqlDbType.NVarChar,30).Value=unitDelivery.Number;
                config.ExecuteNonQuery();
            }
            var visibleDeliveries=repo.ListSupplierDeliveries(true,"case-user",hideConfiguredDeliveries:true);
            Assert.DoesNotContain(visibleDeliveries,d=>d.Number==unitDelivery.Number);
            Assert.Contains(visibleDeliveries,d=>d.Number==looseDeliveries[0].Number);
            Assert.Contains(repo.ListSupplierDeliveries(true,"case-user"),d=>d.Number==unitDelivery.Number);
            Assert.Contains(repo.ListSupplierDeliveries(false,null,hideConfiguredDeliveries:true),d=>d.Number==unitDelivery.Number);
            var unitLabels=repo.ListDeliveryBoxes(unitDelivery.Number,"case-user");
            Assert.Equal(2,unitLabels.Select(b=>b.Number).Distinct().Count());
            Assert.All(unitLabels,b=>Assert.StartsWith("UIT-",b.Number));
            Assert.Equal(caseCount,Count("SELECT COUNT(*) FROM SCM_DeliveryCase"));
            Assert.Equal(2,Count($"SELECT COUNT(*) FROM SCM_DeliveryBox WHERE CaseNo IS NULL AND DeliveryLineID IN (SELECT l.DeliveryLineID FROM SCM_DeliveryLine l JOIN SCM_Delivery d ON d.DeliveryID=l.DeliveryID WHERE d.DeliveryNumber='{unitDelivery.Number}')"));
            // Check arrival and confirmation against the same document that supplies the PDA's receipt labels.
            Sql("""
                CREATE TABLE SYS_Screen(ScreenCode varchar(20) PRIMARY KEY,ModuleCode varchar(20),ProcessCode varchar(20),
                    ScreenName nvarchar(120),ScreenNameEn nvarchar(120),HRef varchar(200),LidLabel varchar(20),
                    PermissionCriteria varchar(10),SortOrder int,IsVisible bit,CreatedBy varchar(20));
                CREATE TABLE SYS_RolePermission(RoleID nvarchar(450),RoleName nvarchar(256),ModuleCode varchar(20),
                    ProcessCode varchar(20),ScreenCode varchar(20),PermissionLevel varchar(10),IsSystemRole bit,
                    EffectiveTS datetime2,CreatedBy varchar(20));
                INSERT SYS_Screen(ScreenCode,ModuleCode,ProcessCode,HRef,LidLabel,SortOrder)
                VALUES('TEST-PICK','WEB','WH','wh/picking-orders','WH-03',3),('TEST-LOG','WEB','WH','wh/log-history','WH-04',4);
                INSERT SYS_RolePermission(RoleID,RoleName,ModuleCode,ProcessCode,ScreenCode,PermissionLevel,IsSystemRole)
                VALUES('editor','Editor','WEB','WH','TEST-PICK','REX',0),('reader','Reader','WEB','WH','TEST-PICK','R_X',0);
                """);
            var trackingMigration=File.ReadAllText(Path.Combine(root.FullName,"dist","migrate_wh_inbound_tracking.sql"));
            Sql(trackingMigration);
            Sql(trackingMigration);
            Assert.Equal(1,Count("SELECT COUNT(*) FROM SYS_Screen WHERE ScreenCode='WH-RECEIPT' AND LidLabel='WH-04' AND SortOrder=4"));
            Assert.Equal(1,Count("SELECT COUNT(*) FROM SYS_Screen WHERE ScreenCode='TEST-LOG' AND LidLabel='WH-05' AND SortOrder=5"));
            Assert.Equal(1,Count("SELECT COUNT(*) FROM SYS_RolePermission WHERE ScreenCode='WH-RECEIPT' AND PermissionLevel='REX'"));
            Assert.Equal(1,Count("SELECT COUNT(*) FROM SYS_RolePermission WHERE ScreenCode='WH-RECEIPT' AND PermissionLevel='R_X'"));
            Assert.Empty(repo.ListInboundTracking());
            Assert.Contains(repo.ListWarehouseReceiptNotes(), note => note.Number == looseNote.Number && note.ReceivedItems == 0);
            var receiptCountBefore=Count("SELECT COUNT(*) FROM WH_InventoryTransaction");
            var preview=repo.CheckInboundArrival(looseNote.Number);
            Assert.Equal(looseNote.Number,preview.Number);
            Assert.Null(preview.ArrivedAt);
            Assert.Empty(repo.ListInboundTracking());
            Assert.Equal(51461,Assert.Throws<SqlException>(()=>repo.CheckInboundArrival(looseLabels[0].Number)).Number);
            Assert.True(repo.SaveInboundTracking(preview.Number,"arrived-user"));
            Assert.NotNull(repo.CheckInboundArrival(looseNote.Number).ArrivedAt);
            Assert.False(repo.SaveInboundTracking(looseNote.Number,"another-user"));
            Assert.Equal(receiptCountBefore,Count("SELECT COUNT(*) FROM WH_InventoryTransaction"));
            var arrived=Assert.Single(repo.ListInboundTracking());
            Assert.Equal("arrived-user",arrived.ArrivedBy);
            Assert.Equal("Arrived",arrived.TrackingStatus);
            Assert.True(arrived.NeedsReceipt);
            var orderDate=Assert.IsType<DateTime>(arrived.OrderDate);
            var dueDate=Assert.IsType<DateTime>(arrived.DueDate);
            Assert.True(orderDate<dueDate);
            var filtered=Assert.Single(repo.ListInboundTracking(from:orderDate,to:orderDate,vendor:"V1"));
            Assert.Equal(arrived.UnitItems,filtered.UnitItems);
            Assert.Empty(repo.ListInboundTracking(from:orderDate,to:orderDate,vendor:"V2"));
            Assert.Empty(repo.ListInboundTracking(from:dueDate,to:dueDate));
            Assert.Equal(arrived.Number,Assert.Single(repo.ListInboundTracking(from:dueDate,to:dueDate,
                dateBasis:ScmRepository.InboundTrackingDate.Due)).Number);
            Assert.True(repo.HasPendingInboundReceipts());
            Assert.Throws<SqlException>(()=>repo.SaveInboundTracking(looseNote.Number,"confirm-user",1));
            Assert.Throws<InvalidOperationException>(()=>repo.ReceiveDeliveryNote(looseNote.Number,"LOCAL","case-user"));
            Assert.Equal(receiptCountBefore,Count("SELECT COUNT(*) FROM WH_InventoryTransaction"));
            Assert.Throws<InvalidOperationException>(()=>repo.ReceiveDeliveryNote(looseNote.Number,"LOCAL","case-user",confirmUnscanned:true));
            var noteScan = Assert.IsType<ScmRepository.WarehouseReceipt>(repo.FindWarehouseReceipt(looseNote.Number));
            Assert.True(noteScan.IsDeliveryNote);
            Assert.Equal(looseLabels.Length, noteScan.Items.Count);
            Assert.All(noteScan.Items, item=>Assert.True(item.ScanRequired && !item.Received));
            var unitScan = Assert.IsType<ScmRepository.WarehouseReceipt>(repo.FindWarehouseReceipt(looseLabels[0].Number));
            Assert.False(unitScan.IsDeliveryNote);
            Assert.Equal(looseNote.Number,unitScan.NoteNumber);
            Assert.Equal(looseLabels[0].Number,Assert.Single(unitScan.Items).Barcode);
            Assert.Null(repo.FindWarehouseReceipt("INVALID-UNIT-ITEM"));
            Sql("INSERT MD_Location(LocationID,ActiveFlag,LocationType,Capacity,AreaCode) VALUES('WEB-RECEIVE',1,'STORAGE',20,'WH'),('WEB-SMALL',1,'STORAGE',4,'WH');");
            Assert.Equal(51419,Assert.Throws<SqlException>(()
                =>repo.ReceiveWarehouseDelivery(looseNote.Number,true,"case-user","WEB-SMALL")).Number);
            Assert.Equal(receiptCountBefore,Count("SELECT COUNT(*) FROM WH_InventoryTransaction"));
            Assert.Equal(1,repo.ReceiveWarehouseDelivery(unitScan.Barcode,false,"case-user","WEB-RECEIVE"));
            var stored = Assert.Single(repo.FindWarehouseReceipt(unitScan.Barcode)!.Items);
            Assert.True(stored.Received);
            Assert.Equal("WEB-RECEIVE",stored.Location);
            var partial=Assert.Single(repo.ListInboundTracking());
            Assert.True(partial.NeedsReceipt);
            Assert.Equal("Partial",partial.TrackingStatus);
            Assert.Equal(1,partial.ReceivedItems);
            Assert.Equal(looseLabels.Length-1,partial.Lines.SelectMany(l=>l.Items).Count(b=>!b.Received));
            Assert.Throws<SqlException>(()=>repo.SaveInboundTracking(looseNote.Number,"confirm-user",partial.ReceiptVersion));

            Assert.Equal(looseLabels.Length-1,repo.ReceiveWarehouseDelivery(looseNote.Number,true,"case-user",null));
            var unassigned = repo.FindWarehouseReceipt(looseNote.Number)!.Items.Where(item=>item.NeedsLocation)
                .Select(item=>item.Barcode).ToArray();
            Assert.Equal(looseLabels.Length-1,unassigned.Length);
            var receiptNote = Assert.Single(repo.ListWarehouseReceiptNotes(),note=>note.Number == looseNote.Number);
            Assert.Equal(looseLabels.Length,receiptNote.ReceivedItems);
            Assert.Equal(unassigned.Length,receiptNote.UnassignedItems);
            Assert.Equal(unassigned.Length,repo.AssignWarehouseReceiptLocation(looseNote.Number,unassigned,"WEB-RECEIVE","case-user"));
            Assert.Throws<InvalidOperationException>(()=>repo.AssignWarehouseReceiptLocation(looseNote.Number,unassigned,"WEB-SMALL","case-user"));
            Assert.Equal(0,Assert.Single(repo.ListWarehouseReceiptNotes(),note=>note.Number == looseNote.Number).UnassignedItems);
            Assert.All(repo.FindWarehouseReceipt(looseNote.Number)!.Items,item=>Assert.Equal("WEB-RECEIVE",item.Location));
            Assert.Equal(5,Count("SELECT ReceivedQty FROM WH_PurchaseOrder WHERE PoID=7"));
            var ready=Assert.Single(repo.ListInboundTracking());
            Assert.True(ready.CanConfirmReceipt);
            Assert.False(repo.HasPendingInboundReceipts());
            Assert.True(repo.SaveInboundTracking(looseNote.Number,"confirm-user",ready.ReceiptVersion));
            Assert.False(repo.SaveInboundTracking(looseNote.Number,"another-user",ready.ReceiptVersion));
            Assert.Empty(repo.ListInboundTracking());
            var confirmed=Assert.Single(repo.ListInboundTracking(includeConfirmed:true));
            Assert.Equal("confirm-user",confirmed.ConfirmedBy);
            Assert.Equal("Confirmed",confirmed.TrackingStatus);
            Assert.Throws<InvalidOperationException>(()=>repo.ReceiveDeliveryNote(looseNote.Number,"LOCAL","case-user",looseLabels.Select(b=>b.Number).ToArray()));
            Assert.Equal(receiptCountBefore+looseLabels.Length+unassigned.Length,Count("SELECT COUNT(*) FROM WH_InventoryTransaction"));
            using(var connection=factory.OpenConnection())
            using(var cancel=new SqlCommand(PdaWarehouseSql.InboundCancel,connection))
            {
                cancel.Parameters.Add("@ReceiveMode",SqlDbType.NVarChar,10).Value="LOCAL";
                cancel.Parameters.Add("@LotBarcode",SqlDbType.NVarChar,50).Value=looseLabels[0].Number;
                cancel.Parameters.Add("@UserId",SqlDbType.VarChar,20).Value="case-user";
                cancel.ExecuteNonQuery();
            }
            var reopened=Assert.Single(repo.ListInboundTracking());
            Assert.True(reopened.NeedsReceipt);
            Assert.Null(reopened.ConfirmedAt);
            Assert.True(repo.HasPendingInboundReceipts());
            Sql("UPDATE MD_Item SET ScanRequired=0 WHERE ItemNo='PART-1';");
            Assert.Equal(1,repo.ReceiveDeliveryNote(looseNote.Number,"LOCAL","case-user"));
            Assert.True(Assert.Single(repo.ListInboundTracking()).CanConfirmReceipt);

            // Stock Count uses the same received warehouse LOT, alongside separate SUB and ASSY lots.
            Sql("""
                INSERT SYS_Screen(ScreenCode,ModuleCode,ProcessCode,HRef,LidLabel,SortOrder)
                VALUES('TEST-WH-INV','WEB','WH','wh/inventory','WH-01',1),('TEST-FG-INV','WEB','FG','fg/inventory','FG-01',1);
                INSERT SYS_RolePermission(RoleID,RoleName,ModuleCode,ProcessCode,ScreenCode,PermissionLevel,IsSystemRole)
                VALUES('ROLE-SYSADMIN','System Administrator','WEB','WH','TEST-WH-INV','RXX',1),
                      ('reader','Reader','WEB','FG','TEST-FG-INV','RXX',0);
                INSERT MD_Item(ItemNo,ItemName,ItemType,DefaultUOM,ActiveFlag)
                VALUES('COUNT-SUB','Semi-finished','SUB','KG',1),('COUNT-ASSY','Finished','ASSY','EA',1);
                INSERT WH_Inventory(LotNo,UnitType,PartNo,Qty,ReceivedAt)
                VALUES('COUNT-SUB-1','PART','COUNT-SUB',2.5,SYSDATETIME()),('COUNT-ASSY-1','PART','COUNT-ASSY',2,SYSDATETIME());
                """);
            var countMigration=File.ReadAllText(Path.Combine(root.FullName,"dist","migrate_wh_fg_stock_count.sql"));
            Sql(countMigration);
            Sql(countMigration);
            Assert.Equal(1,Count("SELECT COUNT(*) FROM SYS_RolePermission WHERE ScreenCode='WH-COUNT' AND PermissionLevel='REX'"));
            Assert.Equal(1,Count("SELECT COUNT(*) FROM SYS_RolePermission WHERE ScreenCode='FG-COUNT' AND PermissionLevel='RXX'"));
            var counts = new WarehouseRepository(factory);
            var material = counts.RecordStockCount(false,looseLabels[0].Number,"case-user");
            Assert.NotNull(material.LastScannedAt);
            var secondScan = counts.RecordStockCount(false,material.LotNo,"checker");
            Assert.Equal(material.Qty,secondScan.Qty);
            Assert.Throws<InvalidOperationException>(()=>counts.RecordStockCount(false,"COUNT-SUB-1","case-user"));
            Assert.Throws<InvalidOperationException>(()=>counts.RecordStockCount(true,material.LotNo,"case-user"));
            var sub = counts.RecordStockCount(true,"COUNT-SUB-1","case-user");
            Assert.Equal(2.5m,sub.Qty);
            Assert.Equal(1.125m,counts.SaveStockCount(true,new(sub.LotNo,1.125m,"COUNT_DIFF",null,sub.Qty,sub.Location),"case-user").Qty);
            var assy = counts.RecordStockCount(true,"COUNT-ASSY-1","case-user");
            Assert.Equal(0m,counts.SaveStockCount(true,new(assy.LotNo,0,"COUNT_DIFF","FG count",2,null),"case-user").Qty);
            Assert.Throws<InvalidOperationException>(()=>counts.SaveStockCount(true,new(assy.LotNo,1,"COUNT_DIFF",null,2,null),"case-user"));
            var zeroedMaterial = counts.SaveStockCount(false,new(material.LotNo,0,"COUNT_DIFF","Counted zero",material.Qty,material.Location),"case-user");
            Assert.Equal(0m,zeroedMaterial.Qty);
            var shown = Assert.Single(counts.ListStockCount(false),row=>row.LotNo==material.LotNo);
            Assert.Equal(0m,shown.Qty);
            Assert.Equal(secondScan.LastScannedAt,shown.LastScannedAt);
            Assert.Equal("checker",shown.ScannedBy);
            Assert.Equal(4,Count("SELECT COUNT(*) FROM WH_StockCountScan"));
            Assert.Equal(1,Count("SELECT COUNT(*) FROM WH_InventoryTransaction WHERE TransactionType='ADJ' AND QtyAfter=0 AND Note='Counted zero'"));
            Assert.Equal(1,Count("SELECT COUNT(*) FROM WH_InventoryTransaction WHERE SourceType='FG_ADJUST' AND QtyAfter=0 AND Note='FG count'"));
            var adjustmentLog = Assert.Single(counts.ListStockCountAdjustments(material.LotNo,material.PartNo));
            Assert.Equal((material.Qty,0m,"COUNT_DIFF","Counted zero","case-user"),
                (adjustmentLog.QtyBefore,adjustmentLog.QtyAfter,adjustmentLog.ReasonCode,adjustmentLog.Note,adjustmentLog.Worker));
            Assert.Equal(51465,Assert.Throws<SqlException>(()=>repo.SaveInboundTracking(looseNote.Number,"confirm-user",ready.ReceiptVersion)).Number);
            Assert.Equal(5,Count("SELECT ReceivedQty FROM WH_PurchaseOrder WHERE PoID=7"));
            Sql("UPDATE MD_Item SET ScanRequired=1 WHERE ItemNo='PART-1';");
            Assert.Throws<InvalidOperationException>(()=>repo.ReceiveDeliveryNote(partOnly.Number,"LOCAL","case-user"));
            var partLabel=Assert.Single(repo.ListNoteDeliveries("case-user"),d=>d.NoteNumber==partOnly.Number);
            var partBarcode=Assert.Single(repo.ListDeliveryBoxes(partLabel.Number,"case-user")).Number;
            Assert.Equal(1,repo.ReceiveDeliveryNote(partOnly.Number,"LOCAL","case-user",[partBarcode]));
            Assert.Equal(6,Count("SELECT ReceivedQty FROM WH_PurchaseOrder WHERE PoID=7"));
            Assert.Throws<InvalidOperationException>(()=>repo.ReceiveDeliveryNote(partOnly.Number,"LOCAL","case-user",confirmUnscanned:true));
            // A whole multi-PO note is cancelled atomically; old labels stay void and replacements get new numbers.
            Dictionary<string,string> NoteVersions(string noteNumber)=>repo.ListSupplierDeliveries(true,"case-user")
                .Where(d=>repo.ListNoteDeliveries("case-user").Any(n=>n.Number==d.Number && n.NoteNumber==noteNumber))
                .GroupBy(d=>d.Number).ToDictionary(g=>g.Key,g=>g.First().Version);
            var cancelVersions=NoteVersions(draftNote.Number);
            var cancelledUnits=repo.ListDeliveryCases(null,"case-user",note:draftNote.Number).Select(k=>k.Number).ToArray();
            var cancelledLabels=cancelVersions.Keys.SelectMany(d=>repo.ListDeliveryBoxes(d,"case-user")).Select(b=>b.Number).ToArray();
            var availableBefore=repo.ListCaseParts("PO-MIX-1","case-user").Single(p=>p.PoID==4).Available;
            Assert.Throws<InvalidOperationException>(()=>repo.CancelSupplierDeliveryNote(draftNote.Number,cancelVersions,"other-user","other-user"));
            Assert.Throws<InvalidOperationException>(()=>repo.CancelSupplierDeliveryNote(draftNote.Number,
                cancelVersions.Take(1).ToDictionary(x=>x.Key,x=>x.Value),"case-user","case-user"));
            var staleCancel=new Dictionary<string,string>(cancelVersions);
            staleCancel[staleCancel.Keys.First()]="0000000000000000";
            Assert.Throws<InvalidOperationException>(()=>repo.CancelSupplierDeliveryNote(draftNote.Number,staleCancel,"case-user","case-user"));
            Assert.All(cancelVersions.Keys,d=>Assert.NotEmpty(repo.ListDeliveryBoxes(d,"case-user")));
            Assert.Throws<InvalidOperationException>(()=>repo.CancelSupplierDeliveryNote(mixedNote.Number,NoteVersions(mixedNote.Number),"case-user","case-user"));
            repo.CancelSupplierDeliveryNote(draftNote.Number,cancelVersions,"case-user","case-user");
            Assert.Throws<SqlException>(()=>repo.ReceiveDeliveryNote(draftNote.Number,"LOCAL","case-user",confirmUnscanned:true));
            Assert.All(cancelVersions.Keys,d=>Assert.Empty(repo.ListDeliveryBoxes(d,"case-user")));
            Assert.All(cancelledUnits,k=>Assert.Null(repo.GetDeliveryCase(k,"case-user")));
            Assert.All(repo.ListSupplierDeliveries(true,"case-user").Where(d=>cancelVersions.ContainsKey(d.Number)),d=>Assert.Equal("Cancelled",d.Status));
            Assert.Equal(availableBefore+2,repo.ListCaseParts("PO-MIX-1","case-user").Single(p=>p.PoID==4).Available);
            Assert.All(repo.ListNoteDeliveries("case-user").Where(d=>cancelVersions.ContainsKey(d.Number)),d=>Assert.Equal(draftNote.Number,d.NoteNumber));
            Assert.Throws<InvalidOperationException>(()=>repo.CancelSupplierDeliveryNote(draftNote.Number,cancelVersions,"case-user","case-user"));
            var replacement=repo.CreateDeliveryNoteFromDraftCases(
                [new(["PO-MIX-1"],[new(4,1)]),new(["PO-MIX-2"],[new(5,3)])],DateTime.Today,"case-user","case-user");
            Assert.NotEqual(draftNote.Number,replacement.Number);
            var replacementCases=repo.ListDeliveryCases(null,"case-user",note:replacement.Number);
            Assert.DoesNotContain(replacementCases,k=>cancelledUnits.Contains(k.Number));
            Assert.DoesNotContain(replacementCases.SelectMany(k=>k.Boxes),b=>cancelledLabels.Contains(b.Number));
            Sql("""
                INSERT MD_Item(ItemNo,ItemName,ItemType,DefaultUOM,ActiveFlag)
                VALUES('PART-BOX','Box material','MATERIAL','BOX',1);
                INSERT SCM_ItemVendor(ItemNo,VendorID,PackingQty,ActiveFlag) VALUES('PART-BOX','V1',NULL,1);
                INSERT WH_PurchaseOrder(PoID,PoNumber,PoLineNo,VendorID,ItemNo,UnitCode,ReceivedQty,OrderQty,Status,OrderDate,DueDate,SupplierConfirmedAt,DeliveryDestination)
                VALUES(8,'PO-BOX',1,'V1','PART-BOX','BOX',0,2,'Open',SYSDATETIME(),SYSDATETIME(),SYSDATETIME(),'EOS');
                """);
            Assert.Empty(repo.ListCaseParts("PO-BOX","case-user"));
            var boxLine=Assert.Single(Assert.Single(repo.ListPurchaseOrders(true,"case-user",confirmedOnly:true)
                .Where(p=>p.Number=="PO-BOX")).Lines);
            Assert.Equal("BOX",boxLine.Unit);
            Assert.Equal(2m,boxLine.Quantity);
            Assert.DoesNotContain(repo.ListPortalPackingQuantities("case-user"),p=>p.ItemNo=="PART-BOX");
            Assert.Throws<InvalidOperationException>(()=>repo.CreatePreparedCase("PO-BOX",[new(8,1)],"case-user"));
            // Regression: original LOT receipt, not adjusted stock, is the PO reversal basis.
            Sql("""
                INSERT MD_Item(ItemNo,ItemName,ItemType,DefaultUOM,ActiveFlag) VALUES('PART-LOT','Normal material','MATERIAL','EA',1);
                INSERT WH_PurchaseOrder(PoID,PoNumber,PoLineNo,ItemNo,UnitCode,ReceivedQty,OrderQty,Status)
                VALUES(90,'PO-LOT',1,'PART-LOT','EA',0,100,'Open');
                INSERT tbl_Lot(LotCode,ItemNo,RemainingQty,BatchSize) VALUES('NORMAL-LOT','PART-LOT',30,30);
                """);
            void LotCommand(string sql, bool receive=false, string barcode="NORMAL-LOT")
            {
                using var c=factory.OpenConnection();
                using var cmd=new SqlCommand(sql,c);
                cmd.Parameters.Add("@ReceiveMode",SqlDbType.NVarChar,10).Value="LOCAL";
                cmd.Parameters.Add("@LotBarcode",SqlDbType.NVarChar,50).Value=barcode;
                cmd.Parameters.Add("@UserId",SqlDbType.VarChar,20).Value="tester";
                if(receive)
                {
                    cmd.Parameters.Add("@LocationId",SqlDbType.VarChar,50).Value=DBNull.Value;
                    cmd.Parameters.Add("@SimulateFailure",SqlDbType.Bit).Value=false;
                }
                cmd.ExecuteNonQuery();
            }
            LotCommand(PdaWarehouseSql.InboundReceive,true);
            Sql("""
                UPDATE WH_Inventory SET Qty=25 WHERE LotNo='NORMAL-LOT';
                INSERT WH_InventoryTransaction(TransactionType,PartNo,LotNo,QtyBefore,QtyChange,QtyAfter)
                VALUES('ADJ','PART-LOT','NORMAL-LOT',30,-5,25);
                """);
            LotCommand(PdaWarehouseSql.InboundCancel);
            Assert.Equal(0,Count("SELECT ReceivedQty FROM WH_PurchaseOrder WHERE PoID=90"));
            LotCommand(PdaWarehouseSql.InboundReceive,true);
            Assert.Equal(30,Count("SELECT ReceivedQty FROM WH_PurchaseOrder WHERE PoID=90"));
            Sql("""
                UPDATE WH_Inventory SET Qty=29 WHERE LotNo='NORMAL-LOT';
                INSERT WH_InventoryTransaction(TransactionType,PartNo,LotNo,QtyBefore,QtyChange,QtyAfter)
                VALUES('OUT','PART-LOT','NORMAL-LOT',30,-1,29);
                """);
            Assert.Throws<SqlException>(()=>LotCommand(PdaWarehouseSql.InboundCancel));
            Assert.Equal(30,Count("SELECT ReceivedQty FROM WH_PurchaseOrder WHERE PoID=90"));
            Assert.Equal(29,Count("SELECT Qty FROM WH_Inventory WHERE LotNo='NORMAL-LOT'"));

            Sql("INSERT MD_Item(ItemNo,ItemName,ItemType,DefaultUOM,ActiveFlag) VALUES('PART-LOCAL','Local resin','MATERIAL','G',1);");
            var issued = await new WarehouseRepository(factory).IssueLocalLabelAsync("PART-LOCAL","V1",120m,"KG",120000m,"G");
            Assert.Matches(@"^UIT-LOCAL-\d{8}-\d{4}$",issued.Barcode);
            using (var c = factory.OpenConnection())
            using (var scan = new SqlCommand(PdaWarehouseSql.InboundScan,c))
            {
                scan.Parameters.Add("@ReceiveMode",SqlDbType.NVarChar,10).Value = "LOCAL";
                scan.Parameters.Add("@LotBarcode",SqlDbType.NVarChar,50).Value = issued.Barcode;
                using var reader = scan.ExecuteReader();
                Assert.True(reader.Read());
                Assert.Equal(("Y",120m,"KG"),(reader["YN"],reader["QTY"],reader["UNIT"]));
            }
            LotCommand(PdaWarehouseSql.InboundReceive,true,issued.Barcode);
            Assert.Equal(120000,Count("SELECT Qty FROM WH_Inventory WHERE PartNo='PART-LOCAL'"));
            Assert.Equal(51416,Assert.Throws<SqlException>(()=>LotCommand(PdaWarehouseSql.InboundReceive,true,issued.Barcode)).Number);
            LotCommand(PdaWarehouseSql.InboundCancel,barcode:issued.Barcode);
            Assert.Equal(0,Count("SELECT COUNT(*) FROM WH_Inventory WHERE PartNo='PART-LOCAL'"));
            LotCommand(PdaWarehouseSql.InboundReceive,true,issued.Barcode);
            Assert.Equal(120000,Count("SELECT Qty FROM WH_Inventory WHERE PartNo='PART-LOCAL'"));

            // Empty pallet recovery records an asset event, without changing product inventory.
            Sql("""
                CREATE TABLE MD_Customer(CustomerID varchar(20) PRIMARY KEY,CustomerName nvarchar(100));
                CREATE TABLE MD_Pallet(PalletNo varchar(50) PRIMARY KEY,ShippedCustomerID varchar(20),ShippedAt datetime2,
                    ReturnedAt datetime2,ShippedFlag bit,ActiveFlag bit,ModifiedBy varchar(20),ModifiedTS datetime2);
                CREATE TABLE SYS_AuditLog(EventTS datetime2,ActorUserID nvarchar(450),ModuleCode varchar(10),ActionType varchar(20),
                    TargetEntity varchar(40),TargetID varchar(40),BeforeValueJSON nvarchar(max),AfterValueJSON nvarchar(max),
                    Result varchar(10),Note nvarchar(500),CreatedBy varchar(20),CreatedTS datetime2);
                INSERT MD_Customer VALUES('C1','Customer One');
                INSERT MD_Pallet(PalletNo,ShippedCustomerID,ShippedAt,ShippedFlag,ActiveFlag)
                VALUES('PALLET-RETURN','C1',SYSDATETIME(),1,1);
                INSERT WH_Inventory(LotNo,UnitType,Qty) VALUES('PALLET-RETURN','PALLET',0);
                """);
            var fg=new FinishedGoodsRepository(factory);
            var pallet=fg.ScanEmptyPalletReturn("PALLET-RETURN");
            Assert.Throws<InvalidOperationException>(()=>fg.ReceiveEmptyPalletReturn(new(pallet.PalletNo,pallet.ShippedAt.AddDays(-1)),"tester"));
            Sql("INSERT WH_Inventory(LotNo,UnitType,ParentLotNo,Qty) VALUES('ATTACHED','PART','PALLET-RETURN',1);");
            Assert.Throws<SqlException>(()=>fg.ReceiveEmptyPalletReturn(new(pallet.PalletNo,pallet.ShippedAt),"tester"));
            Assert.Equal(1,Count("SELECT ShippedFlag FROM MD_Pallet WHERE PalletNo='PALLET-RETURN'"));
            // A separately returned product retains its historical PalletNo but is no longer attached.
            Sql("UPDATE WH_Inventory SET ParentLotNo=NULL,PalletNo='PALLET-RETURN' WHERE LotNo='ATTACHED';");
            var inventoryBefore=Count("SELECT SUM(Qty) FROM WH_Inventory");
            var transactionsBefore=Count("SELECT COUNT(*) FROM WH_InventoryTransaction");
            Sql("""
                CREATE TRIGGER FailPalletReturnAudit ON SYS_AuditLog AFTER INSERT AS
                THROW 52022,'Simulated audit failure.',1;
                """);
            Assert.Throws<SqlException>(()=>fg.ReceiveEmptyPalletReturn(new(pallet.PalletNo,pallet.ShippedAt),"tester"));
            Assert.Equal(1,Count("SELECT ShippedFlag FROM MD_Pallet WHERE PalletNo='PALLET-RETURN'"));
            Assert.Equal(transactionsBefore,Count("SELECT COUNT(*) FROM WH_InventoryTransaction"));
            Assert.Equal(0,Count("SELECT COUNT(*) FROM SYS_AuditLog WHERE TargetEntity='MD_Pallet'"));
            Sql("DROP TRIGGER FailPalletReturnAudit;");
            Assert.NotNull(fg.ReceiveEmptyPalletReturn(new(pallet.PalletNo,pallet.ShippedAt),"tester").ReturnedAt);
            Assert.Equal(0,Count("SELECT ShippedFlag FROM MD_Pallet WHERE PalletNo='PALLET-RETURN'"));
            Assert.Equal(inventoryBefore,Count("SELECT SUM(Qty) FROM WH_Inventory"));
            Assert.Equal(transactionsBefore+1,Count("SELECT COUNT(*) FROM WH_InventoryTransaction"));
            Assert.Equal(1,Count("""
                SELECT COUNT(*) FROM WH_InventoryTransaction T JOIN MD_Pallet P ON P.PalletNo=T.LotNo
                WHERE T.LotNo='PALLET-RETURN' AND T.TransactionType='IN'
                    AND T.SourceType='PALLET_RETURN' AND T.ReasonCode='PALLET_RETURN'
                    AND T.PartNo IS NULL AND T.LocationNo IS NULL
                    AND T.QtyBefore=0 AND T.QtyChange=0 AND T.QtyAfter=0
                    AND T.OperatorID='tester' AND T.CreatedBy='tester' AND T.TransactionTime=P.ReturnedAt;
                """));
            Assert.Equal(1,Count("SELECT COUNT(*) FROM SYS_AuditLog WHERE TargetEntity='MD_Pallet'"));
            Assert.Throws<InvalidOperationException>(()=>fg.ReceiveEmptyPalletReturn(new(pallet.PalletNo,pallet.ShippedAt),"tester"));
            Assert.Equal(transactionsBefore+1,Count("SELECT COUNT(*) FROM WH_InventoryTransaction"));
            Sql("UPDATE SCM_PortalVendorUser SET LockedFlag=1 WHERE UserID='case-user';");
            Assert.Empty(repo.ListPortalDeliveryDiscrepancies("case-user"));
        }
        finally
        {
            SqlConnection.ClearAllPools();
            using var cmd=new SqlCommand($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];",master);
            cmd.ExecuteNonQuery();
        }
    }
}
