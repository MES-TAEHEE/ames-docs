using System.Net;
using System.Net.Http.Json;
using AMES.Contracts.Dto;

namespace AMES.Pda.Services;

public sealed class WarehouseApi(HttpClient http, AuthState auth, SparePartsApi spareParts,
    FinishedGoodsApi fgApi) : PdaApi(http, auth)
{
    public Task<LocalLabelOptions> LocalLabelOptionsAsync()
        => GetRequiredAsync<LocalLabelOptions>("/api/wh/local-labels/options", "Local label options are unavailable.");

    public async Task<List<LocalLabelIssued>> IssueLocalLabelsAsync(LocalLabelRequest request)
    {
        Authorize();
        if (request.LabelCount == 1)
        {
            using var single = await _http.PostAsJsonAsync("/api/wh/local-labels", request);
            if (!single.IsSuccessStatusCode)
                throw new InvalidOperationException(await ReadServiceErrorAsync(single, "The local label could not be created."));
            var label = await single.Content.ReadFromJsonAsync<LocalLabelIssued>()
                ?? throw new InvalidOperationException("No label number was returned.");
            return [label];
        }

        using var response = await _http.PostAsJsonAsync("/api/wh/local-labels/batch", request);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await ReadServiceErrorAsync(response, response.StatusCode == HttpStatusCode.NotFound
                ? "Batch label printing requires an API update." : "The local labels could not be created."));
        var labels = await response.Content.ReadFromJsonAsync<List<LocalLabelIssued>>();
        return labels?.Count == request.LabelCount ? labels
            : throw new InvalidOperationException("The API did not return the requested label count.");
    }

    public Task<LocalLabelIssued> FindLocalLabelAsync(string barcode)
        => GetRequiredAsync<LocalLabelIssued>($"/api/wh/local-labels/reprint?barcode={Uri.EscapeDataString(barcode)}",
            "Could not load the label. Check that the API supports reprinting.");

    public Task<List<LocalLabelIssued>> SearchLocalLabelsAsync(string barcode, CancellationToken cancellationToken)
        => GetRequiredAsync<List<LocalLabelIssued>>($"/api/wh/local-labels/search?barcode={Uri.EscapeDataString(barcode)}",
            "Could not search local labels. Check that the API supports label search.", cancellationToken);

    public Task<AMES.Contracts.Dto.PickingRequestOptionsDto> PickingRequestOptionsAsync()
        => GetRequiredAsync<AMES.Contracts.Dto.PickingRequestOptionsDto>("/api/wh/picking-requests/options",
            "Picking Request could not be loaded. Check the API connection and your permissions.");

    public async Task<AMES.Contracts.Dto.PickingRequestCreatedDto> CreatePickingRequestAsync(AMES.Contracts.Dto.CreatePickingRequestDto request)
    {
        Authorize();
        using var response=await _http.PostAsJsonAsync("/api/wh/picking-requests",request);
        if(response.StatusCode==HttpStatusCode.Conflict)
        {
            var conflict=await response.Content.ReadFromJsonAsync<AMES.Contracts.Dto.PickingRequestConflictDto>();
            if(conflict?.ExistingOrders is {Count:>0})throw new AMES.Contracts.Exceptions.PickingRequestExistsException(conflict.ExistingOrders);
        }
        if(!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await ReadServiceErrorAsync(response,"Picking Request could not be created."));
        return await response.Content.ReadFromJsonAsync<AMES.Contracts.Dto.PickingRequestCreatedDto>()
            ?? throw new InvalidOperationException("No request number was returned. Check Picking Orders before retrying.");
    }

    public Task<List<AMES.Contracts.Dto.ExistingPickingRequestDto>> ExistingPickingRequestsAsync(string destination,string partNo)
        =>GetRequiredAsync<List<AMES.Contracts.Dto.ExistingPickingRequestDto>>(
            $"/api/wh/picking-requests/existing?destination={Uri.EscapeDataString(destination)}&partNo={Uri.EscapeDataString(partNo)}",
            "Existing picking orders could not be checked. Please retry.");
    public Task<AMES.Contracts.Dto.PdaTransactionPageDto> TransactionPageAsync(string? search,DateTime? from,DateTime? to,
        string? worker=null,string? reason=null,string? direction=null,DateTime? beforeAt=null,long? beforeId=null,
        int? deliveryId=null,string? partNo=null,string? stockKind=null)
    {
        var query=new List<string>{"pageSize=100"};
        void Add(string key,string? value){if(!string.IsNullOrWhiteSpace(value))query.Add(key+"="+Uri.EscapeDataString(value));}
        Add("search",search);Add("from",from?.ToString("yyyy-MM-dd"));Add("to",to?.ToString("yyyy-MM-dd"));
        Add("worker",worker);Add("reason",reason);Add("direction",direction);Add("stockKind",stockKind);
        Add("beforeAt",beforeAt?.ToString("O",System.Globalization.CultureInfo.InvariantCulture));
        Add("beforeId",beforeId?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add("deliveryId",deliveryId?.ToString(System.Globalization.CultureInfo.InvariantCulture));Add("partNo",partNo);
        return GetRequiredAsync<AMES.Contracts.Dto.PdaTransactionPageDto>("/api/wh/transaction-feed?"+string.Join("&",query),
            "Transaction history could not be loaded. Please retry.");
    }

    public Task<List<AMES.Contracts.Dto.PdaTransactionPartDto>> TransactionPartsAsync(int deliveryId)
        =>GetRequiredAsync<List<AMES.Contracts.Dto.PdaTransactionPartDto>>($"/api/wh/transaction-feed/dcr/{deliveryId}/parts",
            "DCR part history could not be loaded. Please retry.");

    public Task<List<AMES.Contracts.Dto.SupplierDeliveryProgressDto>> SupplierDeliveriesAsync(DateTime from, DateTime to, string? search = null)
        => GetRequiredAsync<List<AMES.Contracts.Dto.SupplierDeliveryProgressDto>>(
            $"/api/wh/inbound/deliveries?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}&search={Uri.EscapeDataString(search ?? "")}",
            "Delivery schedule service is unavailable.");

    public Task<List<AMES.Contracts.Dto.SupplierDeliveryProgressDto>> InboundTrackingAsync(bool includeConfirmed)
        => GetRequiredAsync<List<AMES.Contracts.Dto.SupplierDeliveryProgressDto>>(
            $"/api/wh/inbound/tracking?includeConfirmed={(includeConfirmed ? "true" : "false")}",
            "Inbound tracking is unavailable. Please retry.");

    public Task<bool> HasPendingInboundReceiptsAsync()
        => GetRequiredAsync<bool>("/api/wh/inbound/tracking/attention", "Inbound tracking is unavailable.");

    public Task<AMES.Contracts.Dto.InboundArrivalDto> CheckInboundArrivalAsync(string number)
        => GetRequiredAsync<AMES.Contracts.Dto.InboundArrivalDto>(
            $"/api/wh/inbound/tracking/arrival?number={Uri.EscapeDataString(number.Trim())}",
            "Delivery Note lookup is unavailable.");

    public async Task<bool> RecordInboundArrivalAsync(string number)
    {
        Authorize();
        using var response = await _http.PostAsJsonAsync("/api/wh/inbound/tracking/arrival", new { Number = number });
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await ReadServiceErrorAsync(response, "Unable to record the arrival."));
        return await response.Content.ReadFromJsonAsync<bool>();
    }

    public async Task ConfirmInboundReceiptAsync(string number, long receiptVersion)
    {
        Authorize();
        using var response = await _http.PostAsJsonAsync("/api/wh/inbound/tracking/confirm", new { Number = number, ReceiptVersion = receiptVersion });
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await ReadServiceErrorAsync(response, "Unable to confirm the receipt."));
    }

    public Task<List<string>> WhAdjustmentLinesAsync() => GetRequiredAsync<List<string>>(
        "/api/wh/adjust/lines", "Line inventory service is unavailable.");

    public Task<List<InboundRow>>         WhInboundTodayAsync()    => Get<List<InboundRow>>("/api/wh/inbound/today");
    public async Task<List<InventoryRow>> WhInventoryAsync(string? q = null, DateTime? dateFrom = null, DateTime? dateTo = null,
        bool simulateFailure = false, string? areaCode = null, string? stockKind = null)
    {
        if (string.Equals(areaCode, SparePartsAreaCode, StringComparison.OrdinalIgnoreCase))
            return await spareParts.InventoryAsync(q);

        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(q)) query.Add($"q={Uri.EscapeDataString(q.Trim())}");
        if (dateFrom.HasValue) query.Add($"dateFrom={dateFrom.Value:yyyy-MM-dd}");
        if (dateTo.HasValue) query.Add($"dateTo={dateTo.Value:yyyy-MM-dd}");
        if (!string.IsNullOrWhiteSpace(areaCode)) query.Add($"areaCode={Uri.EscapeDataString(areaCode.Trim())}");
        if (simulateFailure) query.Add("simulateFailure=true");
        if (stockKind is not null) query.Add($"stockKind={Uri.EscapeDataString(stockKind)}");
        var url = "/api/wh/inventory" + (query.Count == 0 ? "" : "?" + string.Join("&", query));
        return await GetRequiredAsync<List<InventoryRow>>(url, "Inventory service is unavailable.");
    }

    public async Task<InventoryTestChangeResult> WhToggleInventoryTestQtyAsync()
    {
        Authorize();
        using var response = await _http.PostAsync("/api/wh/inventory/test/toggle-qty", null);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await ReadServiceErrorAsync(response, "Inventory refresh test failed."));
        return await response.Content.ReadFromJsonAsync<InventoryTestChangeResult>()
               ?? new InventoryTestChangeResult(false, "Inventory refresh test returned no result.", "", 0);
    }

    public async Task<InventoryScanLookupRow?> WhInventoryScanAsync(string? scanText, string? areaCode = null)
    {
        if (string.IsNullOrWhiteSpace(scanText))
            return null;

        var value = scanText.Trim();
        if (string.Equals(areaCode, SparePartsAreaCode, StringComparison.OrdinalIgnoreCase))
            return await spareParts.InventoryScanAsync(value);
        return await GetRequiredAsync<InventoryScanLookupRow>(
            $"/api/wh/inventory/scan?scanText={Uri.EscapeDataString(value)}",
            "Inventory scan service is unavailable.");
    }

    public async Task<List<InventoryLocationRow>> WhInventoryLocationsAsync(string itemNo, DateTime? dateFrom = null, DateTime? dateTo = null,
        string? areaCode = null, string? stockKind = null)
    {
        if (string.Equals(areaCode, SparePartsAreaCode, StringComparison.OrdinalIgnoreCase))
            return await spareParts.InventoryLocationsAsync(itemNo);

        var query = new List<string> { $"itemNo={Uri.EscapeDataString(itemNo.Trim())}" };
        if (dateFrom.HasValue) query.Add($"dateFrom={dateFrom.Value:yyyy-MM-dd}");
        if (dateTo.HasValue) query.Add($"dateTo={dateTo.Value:yyyy-MM-dd}");
        if (!string.IsNullOrWhiteSpace(areaCode)) query.Add($"areaCode={Uri.EscapeDataString(areaCode.Trim())}");
        if (stockKind is not null) query.Add($"stockKind={Uri.EscapeDataString(stockKind)}");
        return await GetRequiredAsync<List<InventoryLocationRow>>(
            "/api/wh/inventory/locations?" + string.Join("&", query),
            "Inventory location service is unavailable.");
    }

    public Task<List<LotStatusRow>> WhInventoryPartLotsAsync(string itemNo, DateTime? dateFrom = null, DateTime? dateTo = null, string? stockKind = null)
    {
        var query = new List<string>();
        if (dateFrom.HasValue) query.Add($"dateFrom={dateFrom.Value:yyyy-MM-dd}");
        if (dateTo.HasValue) query.Add($"dateTo={dateTo.Value:yyyy-MM-dd}");
        if (stockKind is not null) query.Add($"stockKind={Uri.EscapeDataString(stockKind)}");
        var url = $"/api/wh/inventory/part/{Uri.EscapeDataString(itemNo.Trim())}/lots"
            + (query.Count == 0 ? "" : "?" + string.Join("&", query));
        return GetRequiredAsync<List<LotStatusRow>>(url, "Inventory part LOT service is unavailable.");
    }
    public async Task<List<LocationRow>> WhLocationsAsync(string? areaCode = null, string? stockKind = null)
    {
        if (string.Equals(areaCode, SparePartsAreaCode, StringComparison.OrdinalIgnoreCase))
            return await spareParts.LocationsAsync();

        return FilterByArea(
            await GetRequiredAsync<List<LocationRow>>("/api/wh/inventory/location-list" + (stockKind is null ? "" : "?stockKind=" + Uri.EscapeDataString(stockKind)), "Location service is unavailable."),
            row => row.AreaCode, areaCode);
    }
    public async Task<List<LocationRow>> WhLocationMapAsync()
    {
        var rows = await GetRequiredAsync<List<LocationRow>>("/api/wh/locations", "Location map service is unavailable.");
        var warehouseRows = rows.Where(row => !string.Equals(
            row.AreaCode, SparePartsAreaCode, StringComparison.OrdinalIgnoreCase)).ToList();
        if (warehouseRows.Any(row => string.IsNullOrWhiteSpace(row.AreaCode)
            || string.IsNullOrWhiteSpace(row.X)
            || string.IsNullOrWhiteSpace(row.Y)
            || string.IsNullOrWhiteSpace(row.Z)))
            throw new InvalidOperationException("Warehouse location coordinates are incomplete in the database.");
        return warehouseRows;
    }
    public async Task<List<LocationMapItemRow>> WhLocationMapItemsAsync(string locationId, DateTime? dateFrom = null, DateTime? dateTo = null,
        string? areaCode = null, string? stockKind = null)
    {
        if (string.Equals(areaCode, SparePartsAreaCode, StringComparison.OrdinalIgnoreCase))
            return await spareParts.LocationItemsAsync(locationId);

        async Task<List<LocationMapItemRow>> QueryApiAsync()
        {
            var query = new List<string>();
            if (stockKind is not null) query.Add($"stockKind={Uri.EscapeDataString(stockKind)}");
            if (dateFrom.HasValue)
                query.Add($"dateFrom={Uri.EscapeDataString(dateFrom.Value.ToString("yyyy-MM-dd"))}");
            if (dateTo.HasValue)
                query.Add($"dateTo={Uri.EscapeDataString(dateTo.Value.ToString("yyyy-MM-dd"))}");

            var url = $"/api/wh/inventory/location/{Uri.EscapeDataString(locationId.Trim())}";
            if (query.Count > 0)
                url += "?" + string.Join("&", query);

            return await Get<List<LocationMapItemRow>>(url);
        }

        return await QueryApiAsync();
    }
    public async Task<LocationRow?> WhScanLocationAsync(string locationId, string? areaCode = null)
    {
        if (string.Equals(areaCode, SparePartsAreaCode, StringComparison.OrdinalIgnoreCase))
            return await spareParts.WhScanLocationAsync(locationId);

        try
        {
            Authorize();
            var url = $"/api/wh/location/scan?locationId={Uri.EscapeDataString(locationId.Trim())}";
            using var resp = await _http.GetAsync(url);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                throw new InvalidOperationException("Session expired. Sign in again.");

            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException(await ReadServiceErrorAsync(resp, "Warehouse location service is unavailable."));

            var row = await resp.Content.ReadFromJsonAsync<LocationRow>();
            EnsureArea(row?.AreaCode, areaCode);
            return row;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            throw new InvalidOperationException("Warehouse location service is unavailable.");
        }
    }
    public async Task<ReleaseSlipStatusRow?> WhReleaseSlipStatusAsync(string pickSlipNo)
    {
        Authorize();
        try
        {
            var url = $"/api/wh/release/schedule/{Uri.EscapeDataString(pickSlipNo.Trim())}/status";
            using var resp = await _http.GetAsync(url);
            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent) return null;
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException(await ReadServiceErrorAsync(resp, "Pick Slip lookup failed. Check the API connection."));
            return await resp.Content.ReadFromJsonAsync<ReleaseSlipStatusRow>();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException("Pick Slip lookup failed. Check the API connection and retry.", ex);
        }
    }
    public Task<List<OpenPickingOrderRow>> WhOpenPickingOrdersAsync()
        => Get<List<OpenPickingOrderRow>>("/api/wh/release/picking-orders");
    public Task<List<AMES.Contracts.Dto.PickingPartDto>> WhOpenPickingPartsAsync()
        => Get<List<AMES.Contracts.Dto.PickingPartDto>>("/api/wh/release/picking-parts");
    public Task<List<ReleasePickLineRow>> WhReleaseLinesAsync(string pickSlipNo)
        => Get<List<ReleasePickLineRow>>($"/api/wh/release/schedule/{Uri.EscapeDataString(pickSlipNo)}/lines");
    public async Task<List<ReleaseFifoLotRow>> WhReleaseFifoLotsAsync(string pickSlipNo, string? areaCode = null)
        => await FilterByAreaAsync(
            await Get<List<ReleaseFifoLotRow>>($"/api/wh/release/schedule/{Uri.EscapeDataString(pickSlipNo)}/fifo-lots"),
            row => row.LocationNo, areaCode);
    public async Task<ReleaseLotRow?> WhReleaseLotAsync(string pickSlipNo, string lotNo, string? areaCode = null)
    {
        Authorize();
        try
        {
            var url = $"/api/wh/release/lot?pickSlipNo={Uri.EscapeDataString(pickSlipNo)}&lotNo={Uri.EscapeDataString(lotNo)}";
            using var resp = await _http.GetAsync(url);
            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent) return null;
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException(await ReadServiceErrorAsync(resp, "Picking LOT lookup failed. Check the API connection."));
            var row = await resp.Content.ReadFromJsonAsync<ReleaseLotRow>();
            if (row is not null && !string.IsNullOrWhiteSpace(areaCode))
                await WhScanLocationAsync(row.LocationNo ?? "", areaCode);
            return row;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException("Picking LOT lookup failed. Check the API connection and retry.", ex);
        }
    }
    public async Task<List<LotStatusRow>> WhLotStatusesAsync(string? q = null, string? areaCode = null)
    {
        if (string.Equals(areaCode, SparePartsAreaCode, StringComparison.OrdinalIgnoreCase))
            return await spareParts.LotStatusesAsync(q);

        var rows = await GetRequiredAsync<List<LotStatusRow>>(
            "/api/wh/inventory/lots" + (string.IsNullOrWhiteSpace(q) ? "" : $"?q={Uri.EscapeDataString(q.Trim())}"),
            "Inventory lot service is unavailable.");
        return await FilterByAreaAsync(rows, row => row.LocationId, areaCode);
    }
    public Task<BoxReprintRow> WhBoxReprintAsync(string lotNo) => GetRequiredAsync<BoxReprintRow>(
        $"/api/wh/inventory/box-label/{Uri.EscapeDataString(lotNo)}", "Box label data is unavailable.");
    public Task<HttpResponseMessage> WhReleaseCompleteAsync(ReleaseCompleteReq body)
        => Post("/api/wh/release/complete", body);
    public static Task<string> ReadReleaseErrorAsync(HttpResponseMessage response)
        => ReadServiceErrorAsync(response, "Release could not be completed.");
    public Task<List<OutgoingVendorRow>> WhOutgoingVendorsAsync()
        => Get<List<OutgoingVendorRow>>("/api/wh/release/outgoing/vendors");
    public async Task<DirectOutgoingLotRow?> WhDirectOutgoingLotAsync(string lotNo, string? areaCode = null)
    {
        Authorize();
        using var resp = await _http.GetAsync($"/api/wh/release/outgoing/lot?lotNo={Uri.EscapeDataString(lotNo.Trim())}");
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(await ReadServiceErrorAsync(resp, "Warehouse outgoing service is unavailable."));
        var row = await resp.Content.ReadFromJsonAsync<DirectOutgoingLotRow>();
        if (row is not null && !string.IsNullOrWhiteSpace(areaCode))
            await WhScanLocationAsync(row.LocationId ?? "", areaCode);
        return row;
    }
    public Task<HttpResponseMessage> WhDirectOutgoingAsync(DirectOutgoingReq body)
        => Post("/api/wh/release/outgoing", body);
    public Task<List<TransactionRow>>     WhTransactionsAsync(int days = 7) => Get<List<TransactionRow>>($"/api/wh/transactions?days={days}");

    public async Task<InboundDocumentResult> WhInboundDocumentAsync(string mode, string barcode)
    {
        Authorize();
        var url = $"/api/wh/inbound/document?mode={Uri.EscapeDataString(mode.Trim())}&barcode={Uri.EscapeDataString(barcode.Trim())}";
        using var resp = await _http.GetAsync(url);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(await ReadServiceErrorAsync(resp, "Warehouse document service is unavailable."));

        return await resp.Content.ReadFromJsonAsync<InboundDocumentResult>()
            ?? new InboundDocumentResult(null, [], []);
    }

    public async Task<InboundScanRow?> WhScanInboundAsync(string mode, string barcode)
    {
        try
        {
            Authorize();
            var url = $"/api/wh/inbound/scan?mode={Uri.EscapeDataString(mode.Trim())}&barcode={Uri.EscapeDataString(barcode.Trim())}";
            using var resp = await _http.GetAsync(url);
            if (resp.StatusCode == HttpStatusCode.NoContent) return null;
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException(await ReadServiceErrorAsync(resp, "Warehouse scan service is unavailable."));

            return await resp.Content.ReadFromJsonAsync<InboundScanRow>();
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            throw new InvalidOperationException("Warehouse scan service is unavailable.");
        }
    }


    public async Task<AdjustmentLocation?> ScanAdjustmentLocationAsync(string barcode, bool finishedGoods, string? areaCode = null, bool includeFinishedGoods = false)
    {
        if (string.Equals(areaCode, SparePartsAreaCode, StringComparison.OrdinalIgnoreCase))
            return await spareParts.ScanAdjustmentLocationAsync(barcode);
        if (finishedGoods)
            return await fgApi.ScanAdjustmentLocationAsync(barcode);

        Authorize();
        using var response = await _http.GetAsync(
            $"/api/wh/adjust/location?barcode={Uri.EscapeDataString(barcode.Trim())}&includeFinishedGoods={includeFinishedGoods.ToString().ToLowerInvariant()}");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await ReadServiceErrorAsync(response, "Adjustment location service is unavailable."));
        // An unknown location returns an empty 200 response; the caller then tries a stock barcode.
        if (response.Content.Headers.ContentLength == 0) return null;
        var json = await response.Content.ReadAsStringAsync();
        var row = string.IsNullOrWhiteSpace(json) ? null
            : System.Text.Json.JsonSerializer.Deserialize<AdjustmentLocation>(json, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        if (row is not null && !string.IsNullOrWhiteSpace(areaCode))
            await WhScanLocationAsync(row.LocationId, areaCode);
        return row;
    }

    public async Task<InboundScanRow?> WhScanAdjustAsync(string scanText, string? areaCode = null, bool autoDetect = false)
    {
        if (string.Equals(areaCode, SparePartsAreaCode, StringComparison.OrdinalIgnoreCase))
            return await spareParts.ScanAdjustAsync(scanText);

        try
        {
            Authorize();
            var url = $"/api/wh/adjust/scan?scanText={Uri.EscapeDataString(scanText.Trim())}&autoDetect={autoDetect.ToString().ToLowerInvariant()}";
            using var resp = await _http.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException(await ReadServiceErrorAsync(resp, "Warehouse adjust scan service is unavailable."));

            var row = await resp.Content.ReadFromJsonAsync<InboundScanRow>();
            if (row is not null && !string.IsNullOrWhiteSpace(areaCode))
                await WhScanLocationAsync(row.ReceivedLocation ?? "", areaCode);
            return row;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            throw new InvalidOperationException("Warehouse adjust scan service is unavailable.");
        }
    }

    public async Task<List<WarehouseTransactionRow>> WhWarehouseTransactionsAsync(string? search = null, DateTime? dateFrom = null,
        DateTime? dateTo = null, bool finishedGoods = false, string? areaCode = null, string? stockKind = null)
    {
        if (finishedGoods && stockKind is null)
            return await fgApi.TransactionsAsync(search, dateFrom, dateTo);
        if (string.Equals(areaCode, SparePartsAreaCode, StringComparison.OrdinalIgnoreCase))
            return await spareParts.TransactionsAsync(search, dateFrom, dateTo);

        Authorize();
        var query = new List<string>();
        if (stockKind is not null) query.Add($"stockKind={Uri.EscapeDataString(stockKind)}");
        if (!string.IsNullOrWhiteSpace(search))
            query.Add($"search={Uri.EscapeDataString(search.Trim())}");
        if (dateFrom.HasValue)
            query.Add($"dateFrom={Uri.EscapeDataString(dateFrom.Value.ToString("yyyy-MM-dd"))}");
        if (dateTo.HasValue)
            query.Add($"dateTo={Uri.EscapeDataString(dateTo.Value.ToString("yyyy-MM-dd"))}");

        var url = "/api/wh/warehouse-transactions";
        if (query.Count > 0)
            url += "?" + string.Join("&", query);

        var rows = await _http.GetFromJsonAsync<List<WarehouseTransactionRow>>(url)
            ?? new List<WarehouseTransactionRow>();
        return await FilterByAreaAsync(rows, row => row.LocationId, areaCode);
    }

    public async Task<InboundReceiveResult> WhReceiveInboundAsync(InboundReceiveReq body)
    {
        try
        {
            Authorize();
            using var resp = await _http.PostAsJsonAsync("/api/wh/inbound/receive-lot", body);
            return await ReadInboundReceiveResultAsync(resp);
        }
        catch
        {
            return new InboundReceiveResult(false, "Warehouse receive service is unavailable.", null);
        }
    }

    public async Task<InboundReceiveResult> WhReceiveCaseAsync(string mode, string barcode, IEnumerable<string> scannedBoxes, bool isDeliveryNote=false, bool confirmUnscanned=false)
    {
        try
        {
            Authorize();
            using var response = await _http.PostAsJsonAsync("/api/wh/inbound/receive-document", new { Mode = mode, Barcode = barcode, ScannedBoxes = scannedBoxes.ToArray(), IsDeliveryNote=isDeliveryNote, ConfirmUnscanned=confirmUnscanned });
            return await ReadInboundReceiveResultAsync(response);
        }
        catch
        {
            return new(false, "Delivery receipt service is unavailable.", null);
        }
    }

    public async Task<InboundReceiveResult> WhMoveInboundLocationAsync(InboundReceiveReq body)
    {
        try
        {
            Authorize();
            using var resp = await _http.PostAsJsonAsync("/api/wh/inbound/move-location", body);
            return await ReadInboundReceiveResultAsync(resp);
        }
        catch
        {
            return new InboundReceiveResult(false, "Warehouse location service is unavailable.", null);
        }
    }

    public Task<PutAwaySelectionResult> WhPutAwayScanAsync(string barcode)
        => GetRequiredAsync<PutAwaySelectionResult>(
            $"/api/wh/putaway/scan?barcode={Uri.EscapeDataString(barcode.Trim())}",
            "Warehouse put-away scan service is unavailable.");

    public async Task<InboundReceiveResult> WhConfirmPutAwayAsync(PutAwayConfirmReq body)
    {
        try
        {
            Authorize();
            using var resp = await _http.PostAsJsonAsync("/api/wh/putaway/confirm", body);
            return await ReadInboundReceiveResultAsync(resp);
        }
        catch
        {
            return new InboundReceiveResult(false, "Warehouse put-away service is unavailable.", null);
        }
    }

    public async Task<InboundReceiveResult> WhCancelInboundAsync(InboundCancelReq body)
    {
        try
        {
            Authorize();
            using var resp = await _http.PostAsJsonAsync("/api/wh/inbound/cancel", body);
            return await ReadInboundReceiveResultAsync(resp);
        }
        catch
        {
            return new InboundReceiveResult(false, "Warehouse cancel service is unavailable.", null);
        }
    }

    public async Task<InboundReceiveResult> WhSaveAdjustQtyAsync(AdjustSaveReq body)
    {
        try
        {
            Authorize();
            using var resp = await _http.PostAsJsonAsync("/api/wh/adjust/save", body);
            return await ReadInboundReceiveResultAsync(resp);
        }
        catch
        {
            return new InboundReceiveResult(false, "Warehouse adjustment service is unavailable.", null);
        }
    }

    public async Task<InboundScanRow> CheckStockCountAsync(bool finishedGoods, string barcode)
    {
        var row = await PostStockCountAsync(finishedGoods,"check",new StockCountRequest(barcode));
        return new InboundScanRow(row.ItemType=="ASSY"?"FG":"LOCAL","N",row.LotNo,row.LotNo,
            "dbo.WH_Inventory",null,null,null,null,null,row.PartNo,row.PartName,row.Qty,row.Unit,null,
            null,null,null,null,null,null,null,null,row.Location,"Checked");
    }

    public async Task<StockCountRow> SaveStockCountAsync(bool finishedGoods, StockCountAdjustment adjustment)
        => await PostStockCountAsync(finishedGoods,"count",adjustment);

    async Task<StockCountRow> PostStockCountAsync<T>(bool finishedGoods, string action, T request)
    {
        Authorize();
        using var response = await _http.PostAsJsonAsync($"/api/{(finishedGoods ? "fg" : "wh")}/adjust/{action}",request);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await ReadServiceErrorAsync(response,"Stock Count service is unavailable."));
        return await response.Content.ReadFromJsonAsync<StockCountRow>()
            ?? throw new InvalidOperationException("Stock Count returned an empty result.");
    }

    public async Task WhResetSimpleInboundTestAsync()
    {
        Authorize();
        using var response = await _http.PostAsync("/api/wh/inbound/test/simple-reset", null);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await ReadServiceErrorAsync(response, "Inbound test reset failed."));
    }

    public async Task WhResetPptTestAsync(string screen)
    {
        Authorize();
        using var response = await _http.PostAsync($"/api/wh/test/ppt-reset/{Uri.EscapeDataString(screen)}", null);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await ReadServiceErrorAsync(response, "PPT test reset failed."));
    }

    public async Task WhResetHistoryTestAsync()
    {
        Authorize();
        using var response = await _http.PostAsync("/api/wh/transactions/test/reset", null);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await ReadServiceErrorAsync(response, "Transaction test reset failed."));
    }

    public async Task<AdjustTestResetResult> WhResetAdjustTestAsync()
    {
        Authorize();
        using var response = await _http.PostAsync("/api/wh/adjust/test/reset", null);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await ReadServiceErrorAsync(response, "Adjust test reset failed."));
        return await response.Content.ReadFromJsonAsync<AdjustTestResetResult>()
               ?? new AdjustTestResetResult(false, "Adjust test reset returned no result.", "", 0);
    }

    public Task<HttpResponseMessage> WhPickAsync   (PickReq    body) => Post("/api/wh/release/pick",      body);

    private async Task<List<T>> FilterByAreaAsync<T>(IEnumerable<T> rows, Func<T, string?> locationSelector,
        string? areaCode)
    {
        var list = rows.ToList();
        if (string.IsNullOrWhiteSpace(areaCode)) return list;

        var locationIds = (await WhLocationsAsync(areaCode))
            .Select(row => row.LocationId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return list.Where(row => locationIds.Contains(locationSelector(row) ?? "")).ToList();
    }

}
