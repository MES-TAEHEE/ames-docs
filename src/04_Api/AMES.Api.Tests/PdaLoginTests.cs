using System.Text.Json;
using AMES.Contracts.Dto;
using Xunit;

namespace AMES.Api.Tests;

public sealed class PdaLoginTests
{
    static string Read(string path, [System.Runtime.CompilerServices.CallerFilePath] string source="")
        => File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "../..", path));

    [Fact]
    public void Public_employee_option_contains_only_id_and_name()
    {
        using var json=JsonDocument.Parse(JsonSerializer.Serialize(new LoginEmployeeDto("E001","Operator"),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal(new[]{"employeeNo","employeeName"},json.RootElement.EnumerateObject().Select(p=>p.Name));
    }

    [Fact]
    public void Employee_list_uses_active_accounts_and_web_profile_precedence_without_reading_hashes()
    {
        var code=Read("02_Data/AMES.Data/Repositories/AuthRepository.cs");
        code=code[code.IndexOf("public List<LoginEmployeeDto> ListLoginEmployees()",StringComparison.Ordinal)..];
        code=code[..code.IndexOf("return list;",StringComparison.Ordinal)];
        Assert.Contains("COALESCE(p.AccountStatus,'Active') IN ('Active','')",code);
        Assert.Contains("w.ActiveFlag=1",code);
        Assert.Contains("NOT EXISTS",code);
        Assert.DoesNotContain("PasswordHash",code);
        Assert.DoesNotContain("PinHash",code);

        var api=Read("04_Api/AMES.Api/Endpoints/AuthEndpoints.cs");
        api=api[api.IndexOf("g.MapGet(\"/employees\"",StringComparison.Ordinal)..];
        api=api[..api.IndexOf("g.MapPost(\"/login\"",StringComparison.Ordinal)];
        Assert.Contains("CacheControl = \"no-store\"",api);
        Assert.Contains("PdaScenarioUsers.IsTestAccount",api);
        Assert.Contains("RequireRateLimiting(\"login\")",api);
    }

    [Fact]
    public void Login_keeps_badge_sign_in_and_uses_a_keyboard_free_employee_dialog_with_pin()
    {
        var code=Read("05_Pda/AMES.Pda/Components/Pages/Login.razor");
        Assert.DoesNotContain("RadzenAutoComplete",code);
        var employeePicker=code[code.IndexOf("Component=\"employee-id\"",StringComparison.Ordinal)..code.IndexOf("for=\"login-pin\"",StringComparison.Ordinal)];
        Assert.DoesNotContain("<input",employeePicker,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FocusAsync();",code.Replace("_employeeDialog.FocusAsync();", ""));
        Assert.Contains("aria-haspopup=\"dialog\"",code);
        Assert.Contains("role=\"dialog\"",code);
        Assert.Contains("SelectEmployee(employee)",code);
        Assert.Contains("EmployeeNo = employee.EmployeeNo",code);
        Assert.Contains("_employeeDialog.FocusAsync()",code);
        Assert.Contains("inputmode=\"numeric\"",code);
        Assert.Contains("type=\"password\"",code);
        Assert.Contains("maxlength=\"4\"",code);
        Assert.Contains("value.Where(char.IsAsciiDigit).Take(4)",code);
        Assert.DoesNotContain("pda-login-keypad",code);
        Assert.Contains("Api.LoginAsync(_employeeNo.Trim(), _pin)",code);
        Assert.Contains("Api.LoginByBarcodeAsync(barcode)",code);
        Assert.Contains("BadgeScanParser.Parse(barcode)",code);
        Assert.Contains("EmployeeNo = badge.WorkerNo",code);
        Assert.Contains("if (!badge.IsEosFormat)",code);
        Assert.Contains("_pin = \"\"",code);
        Assert.DoesNotContain("pda-scan-input",code); // manual ID/PIN must not be captured as scanner input
    }

    [Fact]
    public void Login_uses_native_pin_input_and_retains_the_warehouse_quantity_keypad()
    {
        var login=Read("05_Pda/AMES.Pda/Components/Pages/Login.razor");
        var inventory=Read("05_Pda/AMES.Pda/Components/Pages/Wh/Wh03InventoryStatus.razor");
        Assert.Contains("@bind:event=\"oninput\"",login);
        Assert.Contains("class=\"pda-keypad\"",inventory);
    }

    [Fact]
    public void Missing_employee_endpoint_reports_required_server_update_without_changing_api_address()
    {
        var code=Read("05_Pda/AMES.Pda/Components/Pages/Login.razor");
        Assert.Contains("ex.StatusCode == System.Net.HttpStatusCode.NotFound",code);
        Assert.Contains("Server API update required",code);
        Assert.Contains("PdaBarcodeHub.Scanned += OnNativeBarcodeScanned",code);
    }
}
