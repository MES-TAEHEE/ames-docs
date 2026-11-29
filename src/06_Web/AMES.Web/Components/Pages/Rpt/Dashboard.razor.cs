using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using AMES.Data.Services;
using AMES.Web.Services;
using static AMES.Web.Services.ReportDashboardData;

namespace AMES.Web.Components.Pages.Rpt;

public partial class Dashboard
{
    private sealed class Widget(Definition definition)
    {
        public Definition Definition { get; } = definition;
        public Snapshot? Data { get; set; }
        public bool Loading { get; set; } = true;
        public bool Failed { get; set; }
    }
    private sealed record PeriodOption(int Value, string Text);
    private List<Widget> _widgets = [];
    private int _days = 14;
    private DateTime _to = DbClock.Today, _from = DbClock.Today.AddDays(-13);
    private bool _loading, _authorized, _editing, _layoutInitialized, _disposed;
    private string _storageKey = "";
    private string? _warning;
    private ElementReference _grid;
    private IJSObjectReference? _module;
    private DotNetObjectReference<Dashboard>? _reference;
    private readonly Dictionary<string, int> _chartVersions = [];
    private static readonly string[] Palette = ["var(--rpt-blue)", "var(--rpt-green)", "var(--rpt-purple)", "var(--rpt-orange)", "var(--rpt-red)", "var(--rpt-cyan)"];
    private IEnumerable<PeriodOption> PeriodOptions => new[] { 7, 14, 30, 90 }.Select(days => new PeriodOption(days, L["RPT.Dashboard.Days", days]));

    protected override async Task OnInitializedAsync()
    {
        var user = (await Authentication.GetAuthenticationStateAsync()).User;
        _storageKey = "ames.reports.dashboard.v2:" + user.FindFirstValue(ClaimTypes.NameIdentifier);
        await Reload();
    }

    private async Task ChangePeriod(object? value)
    {
        if (value is int days && new[] { 7, 14, 30, 90 }.Contains(days)) { _days = days; await Reload(); }
    }

    private async Task Reload()
    {
        if (_loading) return;
        _loading = true;
        try
        {
            await Permissions.EnsureAsync(Authentication);
            _authorized = Permissions.IsVisible("rpt/dashboard");
            var definitions = _authorized ? Widgets.Where(d => Permissions.IsVisible(d.Path)).ToList() : [];
            var changed = !_widgets.Select(w => w.Definition.Id).SequenceEqual(definitions.Select(d => d.Id));
            _widgets = definitions.Select(d => new Widget(d)).ToList();
            if (changed) _layoutInitialized = false;
            _to = DbClock.Today;
            _from = _to.AddDays(1 - _days);
            await Task.WhenAll(_widgets.Select(LoadWidget));
        }
        catch (Exception ex) { _widgets = []; _authorized = false; _layoutInitialized = false; Logger.LogError(ex, "Report dashboard permission load failed"); _warning = L["RPT.Dashboard.LoadError"]; }
        finally { _loading = false; }
    }

    private async Task LoadWidget(Widget widget)
    {
        var from = _from; var to = _to; var days = _days;
        try
        {
            widget.Data = await Task.Run(() => widget.Definition.Id switch
            {
                "production" => Production(Rpt.ListDailyProduction(days).Where(x => x.Day >= from && x.Day <= to)),
                "defects" => Defects(Rpt.ListDefectAgg(from, to)),
                "shipments" => Shipments(Rpt.ListDailyShipment(days).Where(x => x.Day >= from && x.Day <= to)),
                "inventory" => Inventory(Rpt.ListInventoryStatus(to)),
                "oee" => Oee(Mnt.ListOeeRange(from, to)),
                "on-time" => OnTime(Pp.ListOtdFiltered(from, to, null, null, 5000)),
                "monthly" => Monthly(Rpt.ListMonthlyMetrics(new DateTime(to.Year, to.Month, 1).AddMonths(-5), new DateTime(to.Year, to.Month, 1))),
                "schedule" => Schedule(Rpt.ListScheduleWo(from, to)),
                _ => throw new InvalidOperationException("Unknown report widget.")
            });
        }
        catch (Exception ex) { widget.Failed = true; Logger.LogError(ex, "Report dashboard widget {Widget} failed", widget.Definition.Id); }
        finally { widget.Loading = false; if (!_disposed) await InvokeAsync(StateHasChanged); }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_disposed || _loading || _layoutInitialized || _widgets.Count == 0) return;
        try
        {
            _module ??= await JS.InvokeAsync<IJSObjectReference>("import", "./js/report-dashboard.js");
            _reference ??= DotNetObjectReference.Create(this);
            await _module.InvokeVoidAsync("initialize", _grid, _storageKey, _reference);
            await _module.InvokeVoidAsync("setEditing", _grid, _editing);
            _layoutInitialized = true;
            await InvokeAsync(StateHasChanged);
        }
        catch (JSDisconnectedException) { }
        catch (JSException) { _warning = L["RPT.Dashboard.LayoutError"]; _layoutInitialized = true; await InvokeAsync(StateHasChanged); }
    }

    private async Task ToggleEditing()
    {
        if (_module is null) return;
        _editing = !_editing;
        await _module.InvokeVoidAsync("setEditing", _grid, _editing);
    }
    private async Task ResetLayout() { if (_module is not null) await _module.InvokeVoidAsync("reset", _grid); }
    private void OpenReport(string path) { if (!_editing && _widgets.Any(w => w.Definition.Path == path) && Permissions.IsVisible(path)) Navigation.NavigateTo(path); }
    private void OpenWithKey(KeyboardEventArgs args, string path) { if (args.Key is "Enter" or " ") OpenReport(path); }
    private string ChartKey(string id) => $"{id}:{_chartVersions.GetValueOrDefault(id)}";
    private List<Point> Points(Series series) => series.Points.Select(p => p with { Label = p.Label.StartsWith("RPT.", StringComparison.Ordinal) ? L[p.Label] : p.Label }).ToList();
    private static string Summary(Snapshot data) => data.Value is not { } value ? "—" : data.UnitKey == "%" ? $"{value:N1}%" : $"{value:N0}";
    private string Caption(string id) => id switch { "monthly" => L["RPT.Dashboard.MonthlyRange"], "inventory" => L["RPT.Dashboard.StockAt", _to.ToString(DateFmt.Date)], _ => $"{_from.ToString(DateFmt.Date)} ~ {_to.ToString(DateFmt.Date)}" };
    private static string BarWidth(decimal value, decimal maximum) => $"{Math.Clamp(maximum > 0 ? 100 * value / maximum : 0, 0, 100).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}%";
    private static string FormatAxis(object value) => value is IFormattable number ? number.ToString("N0", System.Globalization.CultureInfo.CurrentCulture) : value.ToString() ?? "";

    [JSInvokable]
    public Task DashboardResized(string id) => InvokeAsync(() =>
    {
        if (_disposed) return;
        foreach (var widget in _widgets.Where(w => id.Length == 0 || w.Definition.Id == id))
            _chartVersions[widget.Definition.Id] = _chartVersions.GetValueOrDefault(widget.Definition.Id) + 1;
        StateHasChanged();
    });
    [JSInvokable]
    public Task LayoutStorageStatus(bool saved) => InvokeAsync(() => { if (_disposed) return; _warning = saved ? null : L["RPT.Dashboard.StorageError"].Value; StateHasChanged(); });
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_module is not null)
        {
            try { await _module.InvokeVoidAsync("dispose", _grid); await _module.DisposeAsync(); }
            catch (JSDisconnectedException) { }
        }
        _reference?.Dispose();
    }
}
