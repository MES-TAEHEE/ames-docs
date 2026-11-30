using AMES.Data.Connection;
using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;
using Xunit;

namespace AMES.Data.Tests;

public sealed class ScmPurchasePolicyTests
{
    [Theory]
    [InlineData(0,1)]
    [InlineData(53,1)]
    [InlineData(3,-1)]
    [InlineData(3,1.0000001)]
    [InlineData(3,1000000000)]
    public void Invalid_settings_are_rejected_before_opening_a_connection(int weeks,decimal minimum)
    {
        var repo=new ScmRepository(new AmesConnectionFactory("Server=invalid;Database=not-used"));
        Assert.Throws<ArgumentException>(()=>repo.SavePurchasePolicy(new("PART-1",weeks,minimum),"ADMIN"));
    }

    [SqlServerFact]
    public void Settings_are_per_item_and_stale_changes_do_not_overwrite_them()
    {
        var database="AMES_SCM_POLICY_TEST_"+Guid.NewGuid().ToString("N");
        var settings=SqlServerFactAttribute.Settings();
        using var master=new SqlConnection(settings.ConnectionString);master.Open();
        using(var create=new SqlCommand($"CREATE DATABASE [{database}]",master))create.ExecuteNonQuery();
        try
        {
            settings.InitialCatalog=database;
            var factory=new AmesConnectionFactory(settings.ConnectionString);
            void Sql(string sql){using var c=factory.OpenConnection();using var cmd=new SqlCommand(sql,c);cmd.ExecuteNonQuery();}
            Sql("CREATE TABLE dbo.MD_Item(ItemNo varchar(20) PRIMARY KEY,ActiveFlag bit); INSERT dbo.MD_Item VALUES('A',1),('B',1),('INACTIVE',0);");
            var root=new DirectoryInfo(AppContext.BaseDirectory);
            while(root is not null&&!File.Exists(Path.Combine(root.FullName,"dist","migrate_scm_purchase_policy.sql")))root=root.Parent;
            Assert.NotNull(root);
            var migration=File.ReadAllText(Path.Combine(root.FullName,"dist","migrate_scm_purchase_policy.sql"));
            Sql(migration);Sql(migration);
            var repo=new ScmRepository(factory);
            var a=new ScmRepository.PurchasePolicy("A",3,100);
            var first=repo.SavePurchasePolicy(a,"ADMIN");
            repo.SavePurchasePolicy(new("B",1,0),"ADMIN");
            var rows=repo.ListPurchasePolicies();
            Assert.Equal(a with{Version=first},rows.Single(p=>p.ItemNo=="A"));
            Assert.Equal(1,rows.Single(p=>p.ItemNo=="B").CoverageWeeks);
            var through=new DateTime(2026,12,10);
            var second=repo.SavePurchasePolicy(a with{CoverageWeeks=4,CoverageThrough=through,Version=first},"ADMIN");
            Assert.NotEqual(first,second);
            Assert.Throws<SqlException>(()=>repo.SavePurchasePolicy(a with{Version=first},"ADMIN"));
            Assert.Throws<SqlException>(()=>repo.SavePurchasePolicy(a,"ADMIN"));
            Assert.Throws<SqlException>(()=>repo.SavePurchasePolicy(a with{ItemNo="INACTIVE"},"ADMIN"));
            Assert.Equal(4,repo.ListPurchasePolicies().Single(p=>p.ItemNo=="A").CoverageWeeks);
            Assert.Equal(through,repo.ListPurchasePolicies().Single(p=>p.ItemNo=="A").CoverageThrough);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            using var drop=new SqlCommand($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];",master);
            drop.ExecuteNonQuery();
        }
    }
}
