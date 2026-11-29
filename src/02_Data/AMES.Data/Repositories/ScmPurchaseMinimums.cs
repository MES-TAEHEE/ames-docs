using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed partial class ScmRepository
{
    public sealed record PurchaseMinimumWarning(string ItemNo,string ItemName,decimal Quantity,decimal Minimum);
    public sealed class PurchaseMinimumException(List<PurchaseMinimumWarning> items)
        :InvalidOperationException("Some quantities are below the current minimum order quantity.")
    {
        public List<PurchaseMinimumWarning> Items {get;}=items;
    }

    public List<PurchaseMinimumWarning> GetPurchaseMinimumWarnings(IEnumerable<PurchaseLine> lines)
    {
        using var c=factory.OpenConnection();return ReadPurchaseMinimums(c,null,lines);
    }

    static List<PurchaseMinimumWarning> ReadPurchaseMinimums(SqlConnection c,SqlTransaction? tx,IEnumerable<PurchaseLine> lines)
    {
        // Older installations and isolated PO fixtures can still use the manual editor before this feature is deployed.
        using(var exists=new SqlCommand("SELECT OBJECT_ID('dbo.SCM_PurchasePolicy','U');",c,tx))
            if(exists.ExecuteScalar() is DBNull)return [];
        using var cmd=new SqlCommand("""
            SELECT P.ItemNo,COALESCE(I.ItemName,P.ItemNo),R.Qty,P.MinimumOrderQty
            FROM dbo.SCM_PurchasePolicy P WITH(HOLDLOCK)
            JOIN (SELECT Item,SUM(Quantity) Qty FROM OPENJSON(@Lines) WITH(Item varchar(20),Quantity decimal(18,3)) GROUP BY Item) R ON R.Item=P.ItemNo
            LEFT JOIN dbo.MD_Item I ON I.ItemNo=P.ItemNo
            WHERE R.Qty>0 AND R.Qty<P.MinimumOrderQty ORDER BY P.ItemNo;
            """,c,tx);
        cmd.Parameters.Add("@Lines",SqlDbType.NVarChar,-1).Value=JsonSerializer.Serialize(lines.Select(l=>new{l.Item,l.Quantity}));
        using var r=cmd.ExecuteReader();var warnings=new List<PurchaseMinimumWarning>();
        while(r.Read())warnings.Add(new(r.GetString(0),r.GetString(1),r.GetDecimal(2),r.GetDecimal(3)));
        return warnings;
    }
}
