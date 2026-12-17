using System;
using System.Collections.Generic;
using UnityEngine;
using Cysharp.Threading.Tasks;
using ClubPoker.Networking;

/// <summary>
/// Single API access point for everything club-scoped: chips, data/export, and admin
/// settings. Replaces ClubChipManager / ClubDataManager / ClubAdminManager, which were
/// three copies of the same singleton scaffold wrapping thin _api calls.
///
/// Views go through this, never ApiClient directly.
///
/// Scene-scoped (ClubScene only) — lives on the ClubViewController GameObject. It holds no
/// state beyond the ApiClient handle, so it does not need to survive scene loads.
///
/// CLIENT-FIRST: a few admin endpoints are not ready yet. While <see cref="UseStub"/> is
/// true those methods return mock data after a short delay so the UI is driveable. The real
/// endpoint path sits in a // TODO next to each — flip UseStub to false once the server is up.
/// </summary>
public class ClubManager : MonoBehaviour
{
    public static ClubManager Instance { get; private set; }

    // Per-endpoint stub gates. Flip each to false once that endpoint is live.
    private const bool StubAdminStats = true;   // GET /admin/stats — not implemented yet

    // "Show only my own rows" on /chips/records and /data (?scope=me). The server
    // returns only the caller's games / trade rows and skips the canViewData / MANAGER
    // checks, so plain members and Table Managers can open them from the member gear
    // (MemberSettingsPanelScript). Admin screens call without it for club-wide data.
    private const bool SupportsPersonalScope = true;

    /// Exchange rate: every DiamondsPerStep diamonds buys ChipsPerStep pool chips.
    /// Exchanges must be a whole multiple of DiamondsPerStep.
    public const long DiamondsPerStep = 100;
    public const long ChipsPerStep = 1000;

    // Resolved lazily: callers can hit this from their own Start(), which may run before
    // this manager's Start().
    private ApiClient _api => ApiClient.Instance;

    private void Awake()
    {
        Instance = this;
    }

    private void OnDestroy()
    {
        if (Instance == this)
            Instance = null;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    #region Chips
    // ═══════════════════════════════════════════════════════════════════════════

    public async UniTask<SendChipsResponse> SendChipsAsync(
        string clubId, List<string> memberIds, long amount)
    {
        var req = new SendChipsRequest { MemberIds = memberIds, Amount = amount };
        return await _api.Post<SendChipsResponse>($"/api/clubs/{clubId}/chips/send-bulk", req);
    }

    public async UniTask<ClaimChipsResponse> ClaimChipsAsync(
        string clubId, List<string> memberIds, long amount, bool claimAll = false)
    {
        var req = new ClaimChipsRequest { MemberIds = memberIds, Amount = amount, ClaimAll = claimAll };
        return await _api.Post<ClaimChipsResponse>($"/api/clubs/{clubId}/chips/claim-bulk", req);
    }

    /// personalOnly = only the signed-in user's rows (server resolves the user from the JWT).
    /// Sends ?scope=me while <see cref="SupportsPersonalScope"/> is on. Must be the plural
    /// /chips/records — the older /chips/record ignores scope and returns A004 to members.
    public async UniTask<ChipRecordsData> GetChipRecordsAsync(
        string clubId, int page = 1, string search = null, string filter = null, int limit = 30,
        bool personalOnly = false)
    {
        var query = $"/api/clubs/{clubId}/chips/records?limit={limit}&page={page}";
        if (!string.IsNullOrEmpty(search))
            query += $"&search={Uri.EscapeDataString(search)}";
        if (!string.IsNullOrEmpty(filter))
            query += $"&type={filter}";
        if (personalOnly && SupportsPersonalScope)
            query += "&scope=me";
        return await _api.Get<ChipRecordsData>(query);
    }

    public async UniTask<ChipRequestResponse> RequestChipsAsync(string clubId, long amount)
    {
        var req = new ChipRequestPayload { Amount = amount };
        return await _api.Post<ChipRequestResponse>($"/api/clubs/{clubId}/chips/request", req);
    }

    public async UniTask<ChipRequestsData> GetPendingRequestsAsync(string clubId)
    {
        return await _api.Get<ChipRequestsData>(
            $"/api/clubs/{clubId}/chips/requests?status=PENDING&limit=50");
    }

    public async UniTask ApproveRequestAsync(string clubId, string requestId)
    {
        await _api.Post<object>(
            $"/api/clubs/{clubId}/chips/requests/{requestId}/approve", new { });
    }

    public async UniTask RejectRequestAsync(string clubId, string requestId)
    {
        await _api.Post<object>(
            $"/api/clubs/{clubId}/chips/requests/{requestId}/reject", new { });
    }

    public async UniTask ApproveAllAsync(string clubId)
    {
        await _api.Post<object>($"/api/clubs/{clubId}/chips/requests/approve-all", new { });
    }

    public async UniTask RejectAllAsync(string clubId)
    {
        await _api.Post<object>($"/api/clubs/{clubId}/chips/requests/reject-all", new { });
    }

    public async UniTask SetAutoRejectAsync(string clubId, bool autoReject)
    {
        await _api.Put<object>(
            $"/api/clubs/{clubId}/chips/auto-reject",
            new AutoRejectRequest { AutoReject = autoReject });
    }

    public async UniTask<AddChipsResponse> AddChipsAsync(string clubId, long amount)
    {
        return await _api.Post<AddChipsResponse>(
            $"/api/clubs/{clubId}/chips/pool",
            new AddChipsRequest { Amount = amount });
    }

    /// Spend diamonds to fund the club pool (Creator / Manager).
    /// POST /api/economy/exchange { clubId, diamonds, chips } — chips at
    /// DiamondsPerStep : ChipsPerStep. The server deducts the diamonds and returns the
    /// new pool total.
    public async UniTask<ExchangeDiamondsResponse> ExchangeDiamondsToPoolAsync(
        string clubId, long diamonds)
    {
        return await _api.Post<ExchangeDiamondsResponse>(
            "/api/economy/exchange",
            new ExchangeDiamondsRequest
            {
                ClubId = clubId,
                Diamonds = diamonds,
                Chips = diamonds / DiamondsPerStep * ChipsPerStep,
            });
    }

    /// <summary>Fetches the chips summary and writes it straight into ClubContext.</summary>
    public async UniTask GetChipsSummaryAsync(string clubId)
    {
        var res = await _api.Get<ChipsSummaryData>($"/api/clubs/{clubId}/chips/summary");
        if (res != null)
        {
            ClubContext.UpdatePoolChips(res.PoolChips, res.MembersChips, res.AgentsCredit);
            ClubContext.AutoReject = res.AutoReject;

            // pendingCount is club-wide, but only Cashier staff handle those requests.
            // An Agent's list is empty, so a count here lit the badge and the red dot
            // with nothing behind them (CP-334).
            ClubContext.PendingCount = ClubContext.CanManageChips ? res.PendingCount : 0;
        }
    }

    #endregion

    // ═══════════════════════════════════════════════════════════════════════════
    #region Members
    // ═══════════════════════════════════════════════════════════════════════════

    public async UniTask<ClubMembersData> GetMembersAsync(
        string clubId, string search = null, bool groupByRole = false, string sortBy = null)
    {
        var query = $"/api/clubs/{clubId}/members?";
        if (!string.IsNullOrEmpty(sortBy))
            query += $"sortBy={sortBy}&";
        query += "limit=100";
        if (!string.IsNullOrEmpty(search))
            query += $"&search={Uri.EscapeDataString(search)}";
        if (groupByRole)
            query += "&groupByRole=true";
        return await _api.Get<ClubMembersData>(query);
    }

    #endregion

    // ═══════════════════════════════════════════════════════════════════════════
    #region Club detail
    // ═══════════════════════════════════════════════════════════════════════════

    public async UniTask<ClubDetailResponse> GetClubDetailAsync(string clubId)
    {
        return await _api.Get<ClubDetailResponse>($"/api/clubs/{clubId}");
    }

    /// Partial PUT — send only the fields being changed.
    /// Keys: feeAllocPercent | scrollMessage | name | badge | ...
    public async UniTask<ClubDetailResponse> UpdateClubAsync(
        string clubId, Dictionary<string, object> fields)
    {
        return await _api.Put<ClubDetailResponse>($"/api/clubs/{clubId}", fields);
    }

    public async UniTask<ClubDetailResponse> UpdateFeeAllocPercentAsync(string clubId, int percent)
    {
        return await UpdateClubAsync(clubId,
            new Dictionary<string, object> { { "feeAllocPercent", percent } });
    }

    public async UniTask DisbandClubAsync(string clubId)
    {
        await _api.Delete<object>($"/api/clubs/{clubId}");
        ForgetClub(clubId);
    }

    /// POST /api/clubs/{clubId}/leave — member quits the club.
    /// Server recalls the member's club chips (see chipsRecalled in the response).
    public async UniTask<LeaveClubResponse> LeaveClubAsync(string clubId)
    {
        var response = await _api.Post<LeaveClubResponse>($"/api/clubs/{clubId}/leave", new { });
        ForgetClub(clubId);
        return response;
    }

    // Out of the club — the home screen mustn't show it from the remembered list.
    private static void ForgetClub(string clubId)
    {
        if (ClubPoker.Auth.AuthManager.Instance != null)
            ClubPoker.Auth.AuthManager.Instance.ForgetClub(clubId);
    }

    /// GET /api/clubs/{clubId}/tables — live tables (used by the scroll-message picker).
    public async UniTask<ClubPoker.Networking.Models.ClubTablesApiResponse> GetClubTablesAsync(string clubId)
    {
        return await _api.Get<ClubPoker.Networking.Models.ClubTablesApiResponse>(
            $"/api/clubs/{clubId}/tables");
    }

    /// POST /api/clubs/{clubId}/scroll-message  { message, tableId }.
    /// tableId is optional (null when no "jump to table" is attached).
    public async UniTask SetScrollMessageAsync(string clubId, string message, string tableId)
    {
        await _api.Post<object>($"/api/clubs/{clubId}/scroll-message",
            new { message, tableId });
    }

    #endregion

    // ═══════════════════════════════════════════════════════════════════════════
    #region Data / Export
    // ═══════════════════════════════════════════════════════════════════════════

    /// personalOnly: see GetChipRecordsAsync — same SupportsPersonalScope gate.
    public async UniTask<ClubDataResponse> GetClubDataAsync(
        string clubId, DateTime from, DateTime to, string variant, bool personalOnly = false)
    {
        string query =
            $"/api/clubs/{clubId}/data?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}&variant={variant}";
        if (personalOnly && SupportsPersonalScope)
            query += "&scope=me";
        return await _api.Get<ClubDataResponse>(query);
    }

    /// <summary>
    /// Builds the .xlsx and spends the diamonds. Returns the file bytes and its
    /// name. Errors: V001 (no/invalid types), G003 (not enough diamonds),
    /// 403 (not a member). Not retried — a retry could charge twice.
    /// </summary>
    public async UniTask<ApiFile> ExportClubDataAsync(string clubId, ExportDataRequest req)
    {
        return await _api.PostForFile($"/api/clubs/{clubId}/data/export", req);
    }

    /// GET …/data/export/history — newest first; the server caps limit at 50.
    public async UniTask<ExportHistoryResponse> GetExportHistoryAsync(string clubId, int page, int limit = 20)
    {
        return await _api.Get<ExportHistoryResponse>(
            $"/api/clubs/{clubId}/data/export/history?page={page}&limit={Mathf.Min(limit, 50)}");
    }

    #endregion

    // ═══════════════════════════════════════════════════════════════════════════
    #region Admin — Club Level
    // ═══════════════════════════════════════════════════════════════════════════

    public async UniTask<ClubLevelConfigResponse> GetClubLevelConfigAsync(string clubId)
    {
        return await _api.Get<ClubLevelConfigResponse>($"/api/clubs/{clubId}/level/config");
    }

    /// Upgrades to the target level; returns the refreshed config.
    public async UniTask<ClubLevelConfigResponse> UpgradeClubLevelAsync(string clubId, int targetLevel)
    {
        return await _api.Post<ClubLevelConfigResponse>(
            $"/api/clubs/{clubId}/level/upgrade", new { targetLevel });
    }

    #endregion

    // ═══════════════════════════════════════════════════════════════════════════
    #region Admin — Notification settings
    // ═══════════════════════════════════════════════════════════════════════════

    public async UniTask<NotificationSettingsData> GetNotificationSettingsAsync(string clubId)
    {
        return await _api.Get<NotificationSettingsData>(
            $"/api/clubs/{clubId}/notification-settings");
    }

    /// Partial update — sends only the flipped flag, e.g. {"clubApplicants":false}.
    /// Keys: clubApplicants | memberLeave | chipsRequest
    public async UniTask<NotificationSettingsData> UpdateNotificationSettingAsync(
        string clubId, string key, bool value)
    {
        var body = new Dictionary<string, bool> { { key, value } };
        return await _api.Put<NotificationSettingsData>(
            $"/api/clubs/{clubId}/notification-settings", body);
    }

    #endregion

    // ═══════════════════════════════════════════════════════════════════════════
    #region Admin — Tables
    // ═══════════════════════════════════════════════════════════════════════════

    /// Closes every table with fewer than two players (MTT excluded, server-side rule).
    public async UniTask DisbandEmptyTablesAsync(string clubId)
    {
        await _api.Post<object>($"/api/clubs/{clubId}/tables/disband-empty", new { });
    }

    #endregion

    // ═══════════════════════════════════════════════════════════════════════════
    #region Admin — Posters
    // ═══════════════════════════════════════════════════════════════════════════

    public async UniTask<PostersResponse> GetPostersAsync(string clubId)
    {
        return await _api.Get<PostersResponse>($"/api/clubs/{clubId}/posters");
    }

    /// url is a base64 data URI ("data:image/jpeg;base64,...").
    public async UniTask<PosterResponse> UploadPosterAsync(
    string clubId,
    string url,
    string filename,
    long fileSize,
    string expiresAt)
    {
        return await _api.Post<PosterResponse>(
            $"/api/clubs/{clubId}/posters",
            new
            {
                url,
                filename,
                fileSize,
                expiresAt
            }
        );
    }

    public async UniTask DeletePosterAsync(string clubId, string posterId)
    {
        await _api.Delete<object>($"/api/clubs/{clubId}/posters/{posterId}");
    }

    /// Publish/reorder posters ("Post" button). TODO: confirm the real endpoint + body shape.
    /// Assumed: POST /api/clubs/{clubId}/posters/order  { posterIds: [...] } in display order.
    public async UniTask PostPostersAsync(string clubId, List<string> orderedPosterIds)
    {
        await _api.Post<object>($"/api/clubs/{clubId}/posters/order",
            new { posterIds = orderedPosterIds });
    }

    #endregion

    // ═══════════════════════════════════════════════════════════════════════════
    #region Admin — Stats (stubbed) & Notification
    // ═══════════════════════════════════════════════════════════════════════════

    public async UniTask<AdminStatsData> GetAdminStatsAsync(string clubId)
    {
        // TODO (live): GET /api/clubs/{clubId}/admin/stats — endpoint doesn't exist yet,
        // so return zeros. Flip StubAdminStats to false once it does.
        if (StubAdminStats)
            return StubStats();

        return await _api.Get<AdminStatsData>($"/api/clubs/{clubId}/admin/stats");
    }

    /// POST /api/clubs/{clubId}/notification  { title, content }
    public async UniTask SendNotificationAsync(string clubId, string title, string content , int days )
    {
        await _api.Post<object>($"/api/clubs/{clubId}/notification", new { title, content , days });
    }

    // ── Mobile Push (LIVE) ────────────────────────────────────────────────────

    /// Player diamond balance (not club-scoped, but the push flow needs it).
    public async UniTask<DiamondsData> GetDiamondsAsync()
    {
        return await _api.Get<DiamondsData>("/api/player/diamonds");
    }

    /// POST /api/clubs/{clubId}/push  { title, content } → cost comes back in the response.
    public async UniTask<PushResponse> SendPushAsync(string clubId, string title, string content, string tableId = null)
    {
        return await _api.Post<PushResponse>($"/api/clubs/{clubId}/push", new { title, content, tableId });
    }

    public async UniTask<PendingPushData> GetPendingPushAsync(string clubId)
    {
        return await _api.Get<PendingPushData>($"/api/clubs/{clubId}/push/pending");
    }
    public async UniTask<PushQuotaData> GetPushQuotaAsync(string clubId)
    {
        return await _api.Get<PushQuotaData>($"/api/clubs/{clubId}/push/quota");
    }

    public async UniTask<NoificationData> GetNotificationAsync(string clubId)
    {
        return await _api.Get<NoificationData>($"/api/clubs/{clubId}/notification/pending");
    }

    public async UniTask<NoificationData> GetCreateNotificationAsync(string clubId)
    {
        return await _api.Get<NoificationData>($"/api/clubs/{clubId}/notification");
    }

    private static AdminStatsData StubStats()
    {
        return new AdminStatsData
        {
            Fee = new AdminStatValue { Today = 0, ThisWeek = 0, LastWeek = 0, Overall = 0 },
            Games = new AdminStatValue { Today = 0, ThisWeek = 0, LastWeek = 0, Overall = 0 },
            PlayerWinnings = new AdminStatValue { Today = 0, ThisWeek = 0, LastWeek = 0, Overall = 0 },
            InsuranceEV = new AdminStatValue { Today = 0, ThisWeek = 0, LastWeek = 0, Overall = 0 },
        };
    }

    #endregion



    #region Club Messages

    private string ClubMessagePath(string clubId)
    {
        if (_api == null) throw new InvalidOperationException("API client is not ready.");
        if (string.IsNullOrWhiteSpace(clubId)) throw new ArgumentException("Club ID is required.");
        return "/api/clubs/" + Uri.EscapeDataString(clubId) + "/messages";
    }

    public async UniTask<ClubMessagesData> GetClubMessagesAsync(string clubId, int page = 1, int limit = 30)
    {
        string path = ClubMessagePath(clubId);
        var result = await _api.Get<ClubMessagesData>(
            path + "?limit=" + Math.Max(1, Math.Min(30, limit)) + "&page=" + Math.Max(1, page));
        if (result == null) throw new InvalidOperationException("Club messages response was empty.");
        return result;
    }

    public async UniTask<ClubMessageReadData> MarkClubMessageReadAsync(string clubId, string messageId)
    {
        string path = ClubMessagePath(clubId);
        if (string.IsNullOrWhiteSpace(messageId)) throw new ArgumentException("Message ID is required.");
        var result = await _api.Post<ClubMessageReadData>(
            path + "/" + Uri.EscapeDataString(messageId) + "/read", new Dictionary<string, object>());
        if (result == null || !result.Read) throw new InvalidOperationException("Club message was not marked read.");
        return result;
    }

    public async UniTask<ClubMessageReadData> MarkAllClubMessagesReadAsync(string clubId)
    {
        var result = await _api.Post<ClubMessageReadData>(
            ClubMessagePath(clubId) + "/read-all", new Dictionary<string, object>());
        if (result == null || !result.Read) throw new InvalidOperationException("Club messages were not marked read.");
        return result;
    }

    public async UniTask<ClubMessageDeleteData> DeleteClubMessageAsync(string clubId, string messageId)
    {
        string path = ClubMessagePath(clubId);
        if (string.IsNullOrWhiteSpace(messageId)) throw new ArgumentException("Message ID is required.");
        var result = await _api.Delete<ClubMessageDeleteData>(path + "/" + Uri.EscapeDataString(messageId));
        if (result == null || !result.Deleted) throw new InvalidOperationException("Club message was not deleted.");
        return result;
    }

    public async UniTask<ClubMessageDeleteData> DeleteReadClubMessagesAsync(string clubId)
    {
        var result = await _api.Delete<ClubMessageDeleteData>(ClubMessagePath(clubId) + "/read");
        if (result == null || !result.Deleted) throw new InvalidOperationException("Read club messages were not deleted.");
        return result;
    }

    #endregion



    public async UniTask<ClubPromosResponse> GetClubPromosAsync(string clubId)
    {
        if (_api == null)
            throw new InvalidOperationException("API client is not ready.");

        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");

        var response = await _api.Get<ClubPromosResponse>(
            "/api/clubs/" + Uri.EscapeDataString(clubId) + "/promos?limit=50"
        );

        if (response == null)
            throw new InvalidOperationException("Promos response was empty.");

        return response;
    }


    public async UniTask<CreateClubPromoResponse> CreateClubPromoAsync(
    string clubId, CreateClubPromoRequest request)
    {
        if (_api == null)
            throw new InvalidOperationException("API client is not ready.");

        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");

        if (request == null || string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("Promo name is required.");

        var response = await _api.Post<CreateClubPromoResponse>(
            "/api/clubs/" + Uri.EscapeDataString(clubId) + "/promos",
            request
        );

        if (response == null || response.Promo == null ||
            string.IsNullOrEmpty(response.Promo.Id))
            throw new InvalidOperationException("Created promo response was empty.");

        return response;
    }


    public async UniTask<CreateClubPromoResponse> ActivateClubPromoAsync(string clubId, string promoId)
    {
        if (_api == null)
            throw new InvalidOperationException("API client is not ready.");
        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");
        if (string.IsNullOrWhiteSpace(promoId))
            throw new ArgumentException("Promo ID is required.");

        var response = await _api.Post<CreateClubPromoResponse>(
            "/api/clubs/" + Uri.EscapeDataString(clubId) + "/promos/" +
            Uri.EscapeDataString(promoId) + "/activate", new { });

        if (response == null || response.Promo == null || response.Promo.Id != promoId)
            throw new InvalidOperationException("Activate promo response was empty or did not match the promo.");
        if (!string.Equals(response.Promo.Status, "ACTIVE", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Promo was not activated. Status: " + response.Promo.Status);
        return response;
    }

    public async UniTask<CreateClubPromoResponse> GetClubPromoAsync(string clubId, string promoId)
    {
        if (_api == null) throw new InvalidOperationException("API client is not ready.");
        if (string.IsNullOrWhiteSpace(clubId) || string.IsNullOrWhiteSpace(promoId))
            throw new ArgumentException("Club ID and promo ID are required.");
        var result = await _api.Get<CreateClubPromoResponse>(
            "/api/clubs/" + Uri.EscapeDataString(clubId) + "/promos/" + Uri.EscapeDataString(promoId));
        if (result == null || result.Promo == null || result.Promo.Id != promoId)
            throw new InvalidOperationException("Promo detail response was empty or mismatched.");
        return result;
    }

    public async UniTask<CreateClubPromoResponse> UpdateClubPromoAsync(
        string clubId, string promoId, CreateClubPromoRequest request)
    {
        if (_api == null) throw new InvalidOperationException("API client is not ready.");
        if (string.IsNullOrWhiteSpace(clubId) || string.IsNullOrWhiteSpace(promoId))
            throw new ArgumentException("Club ID and promo ID are required.");
        if (request == null || string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("Promo name is required.");
        var body = Newtonsoft.Json.Linq.JObject.FromObject(request);
        body["startsAt"] = request.StartsAt == null ? Newtonsoft.Json.Linq.JValue.CreateNull() : new Newtonsoft.Json.Linq.JValue(request.StartsAt);
        body["endsAt"] = request.EndsAt == null ? Newtonsoft.Json.Linq.JValue.CreateNull() : new Newtonsoft.Json.Linq.JValue(request.EndsAt);
        body["repeatCadence"] = request.RepeatCadence == null ? Newtonsoft.Json.Linq.JValue.CreateNull() : Newtonsoft.Json.Linq.JToken.FromObject(request.RepeatCadence);
        var result = await _api.Put<CreateClubPromoResponse>(
            "/api/clubs/" + Uri.EscapeDataString(clubId) + "/promos/" + Uri.EscapeDataString(promoId), body);
        if (result == null || result.Promo == null || result.Promo.Id != promoId)
            throw new InvalidOperationException("Updated promo response was empty or mismatched.");
        return result;
    }

    public async UniTask<ClubJackpotResponse> GetClubJackpotAsync(string clubId)
    {
        if (_api == null)
            throw new InvalidOperationException("API client is not ready.");

        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");

        var response = await _api.Get<ClubJackpotResponse>(
            "/api/clubs/" + Uri.EscapeDataString(clubId) + "/jackpot");

        if (response == null || response.Jackpot == null)
            throw new InvalidOperationException("Jackpot response was empty.");

        return response;
    }

    public async UniTask TopUpClubJackpotAsync(string clubId, decimal amount)
    {
        if (_api == null)
            throw new InvalidOperationException("ApiClient is missing.");

        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");

        if (amount <= 0)
            throw new ArgumentException("Amount must be greater than zero.");

        await _api.Post<object>(
            "/api/clubs/" + Uri.EscapeDataString(clubId) + "/jackpot/topup",
            new { amount });
    }

    public async UniTask WithdrawClubJackpotAsync(string clubId, decimal amount)
    {
        if (_api == null)
            throw new InvalidOperationException("ApiClient is missing.");

        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");

        if (amount <= 0)
            throw new ArgumentException("Amount must be greater than zero.");

        await _api.Post<object>(
            "/api/clubs/" + Uri.EscapeDataString(clubId) + "/jackpot/withdraw",
            new { amount });
    }



    public async UniTask<ClubJackpotResponse> SetClubJackpotEnabledAsync(
    string clubId, bool isEnabled)
    {
        if (_api == null)
            throw new InvalidOperationException("ApiClient is missing.");

        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");

        var response = await _api.Put<ClubJackpotResponse>(
            "/api/clubs/" + Uri.EscapeDataString(clubId) + "/jackpot/config",
            new { isEnabled });

        if (response == null || response.Jackpot == null)
            throw new InvalidOperationException("Jackpot response was empty.");

        return response;
    }



    public async UniTask<ClubJackpotTransactionsResponse>
    GetClubJackpotTransactionsAsync(string clubId)
    {
        if (_api == null)
            throw new InvalidOperationException("ApiClient is missing.");

        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");

        var response = await _api.Get<ClubJackpotTransactionsResponse>(
            "/api/clubs/" + Uri.EscapeDataString(clubId) +
            "/jackpot/transactions?limit=50");

        if (response == null)
            throw new InvalidOperationException(
                "Jackpot transactions response was empty.");

        return response;
    }

    public async UniTask<ClubJackpotWinnersResponse>
    GetClubJackpotWinnersAsync(string clubId)
    {
        if (_api == null)
            throw new InvalidOperationException("ApiClient is missing.");

        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");

        var response = await _api.Get<ClubJackpotWinnersResponse>(
            "/api/clubs/" + Uri.EscapeDataString(clubId) +
            "/jackpot/winners?limit=20");

        if (response == null)
            throw new InvalidOperationException(
                "Jackpot winners response was empty.");

        return response;
    }


    public async UniTask<CreateClubLeaderboardResponse>
    CreateClubLeaderboardAsync(
        string clubId,
        CreateClubLeaderboardRequest request)
    {
        if (_api == null)
            throw new InvalidOperationException("ApiClient is missing.");

        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");

        if (request == null)
            throw new ArgumentNullException(nameof(request));

        var response = await _api.Post<CreateClubLeaderboardResponse>(
            "/api/clubs/" + Uri.EscapeDataString(clubId) + "/leaderboards",
            request);

        if (response == null ||
            response.Leaderboard == null ||
            string.IsNullOrWhiteSpace(response.Leaderboard.Id))
        {
            throw new InvalidOperationException(
                "The server did not return a leaderboard ID.");
        }

        return response;
    }


    public async UniTask<ClubLeaderboardsResponse> GetClubLeaderboardsAsync(
    string clubId,
    int page = 1,
    int limit = 10)
    {
        if (_api == null)
            throw new InvalidOperationException("ApiClient is missing.");

        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");

        if (page < 1 || limit < 1)
            throw new ArgumentException("Page and limit must be positive.");

        string path =
            "/api/clubs/" + Uri.EscapeDataString(clubId) +
            "/leaderboards?status=ALL&page=" +
            page.ToString(System.Globalization.CultureInfo.InvariantCulture) +
            "&limit=" +
            limit.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var response = await _api.Get<ClubLeaderboardsResponse>(path);

        if (response == null)
            throw new InvalidOperationException(
                "Leaderboards response was empty.");

        return response;
    }



    public async UniTask<ClubLeaderboardDetailResponse>
    GetClubLeaderboardDetailAsync(
        string clubId,
        string leaderboardId,
        int page = 1,
        int limit = 20)
    {
        if (_api == null)
            throw new InvalidOperationException("ApiClient is missing.");

        if (string.IsNullOrWhiteSpace(clubId) ||
            string.IsNullOrWhiteSpace(leaderboardId))
        {
            throw new ArgumentException(
                "Club ID and leaderboard ID are required.");
        }

        if (page < 1 || limit < 1)
            throw new ArgumentException("Page and limit must be positive.");

        string path =
            "/api/clubs/" + Uri.EscapeDataString(clubId) +
            "/leaderboards/" + Uri.EscapeDataString(leaderboardId) +
            "?page=" + page.ToString(
                System.Globalization.CultureInfo.InvariantCulture) +
            "&limit=" + limit.ToString(
                System.Globalization.CultureInfo.InvariantCulture);

        var response =
            await _api.Get<ClubLeaderboardDetailResponse>(path);

        if (response == null || response.Leaderboard == null)
            throw new InvalidOperationException(
                "Leaderboard detail response was empty.");

        return response;
    }

    public async UniTask<ClubLeaderboardMyRankResponse>
        GetClubLeaderboardMyRankAsync(
            string clubId,
            string leaderboardId)
    {
        if (_api == null)
            throw new InvalidOperationException("ApiClient is missing.");

        if (string.IsNullOrWhiteSpace(clubId) ||
            string.IsNullOrWhiteSpace(leaderboardId))
        {
            throw new ArgumentException(
                "Club ID and leaderboard ID are required.");
        }

        var response =
            await _api.Get<ClubLeaderboardMyRankResponse>(
                "/api/clubs/" + Uri.EscapeDataString(clubId) +
                "/leaderboards/" + Uri.EscapeDataString(leaderboardId) +
                "/my-rank");

        if (response == null)
            throw new InvalidOperationException(
                "My-rank response was empty.");

        // Entry can be null when the player has not participated.
        return response;
    }


    public async UniTask<DeleteClubLeaderboardResponse>
    DeleteClubLeaderboardAsync(string clubId, string leaderboardId)
    {
        if (_api == null)
            throw new InvalidOperationException("ApiClient is missing.");

        if (string.IsNullOrWhiteSpace(clubId) ||
            string.IsNullOrWhiteSpace(leaderboardId))
        {
            throw new ArgumentException(
                "Club ID and leaderboard ID are required.");
        }

        var response = await _api.Delete<DeleteClubLeaderboardResponse>(
            "/api/clubs/" + Uri.EscapeDataString(clubId) +
            "/leaderboards/" + Uri.EscapeDataString(leaderboardId));

        if (response == null || response.Leaderboard == null)
            throw new InvalidOperationException(
                "Delete response was empty.");

        if (!string.Equals(
                response.Leaderboard.Id,
                leaderboardId,
                StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(
                response.Leaderboard.ClubId,
                clubId,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The server returned a different leaderboard.");
        }

        if (!string.Equals(
                response.Leaderboard.Status,
                "CANCELLED",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The server did not cancel the leaderboard.");
        }

        return response;
    }


    public async UniTask<ClubLeaderboardTemplateResponse>
    SaveClubLeaderboardTemplateAsync(
        string clubId,
        CreateClubLeaderboardRequest request)
    {
        if (_api == null)
            throw new InvalidOperationException("ApiClient is missing.");

        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");

        if (request == null)
            throw new ArgumentNullException(nameof(request));

        // Templates do not include start/end dates.
        var payload = new
        {
            name = request.Name,
            type = request.Type,
            variantFilter = request.VariantFilter,
            bbMin = request.BbMin,
            bbMax = request.BbMax,
            buyInMin = request.BuyInMin,
            buyInMax = request.BuyInMax,
            doubleScores = request.DoubleScores,
            doubleScoreHour = request.DoubleScoreHour,
            autoReward = request.AutoReward,
            prizes = request.Prizes
        };

        var response =
            await _api.Post<ClubLeaderboardTemplateResponse>(
                "/api/clubs/" + Uri.EscapeDataString(clubId) +
                "/leaderboards/templates",
                payload);

        if (response == null ||
            response.Template == null ||
            string.IsNullOrWhiteSpace(response.Template.Id))
        {
            throw new InvalidOperationException(
                "The server did not return a template ID.");
        }

        return response;
    }


    public async UniTask<ClubLeaderboardTemplatesResponse>
    GetClubLeaderboardTemplatesAsync(string clubId)
    {
        if (_api == null)
            throw new InvalidOperationException("ApiClient is missing.");

        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");

        var response =
            await _api.Get<ClubLeaderboardTemplatesResponse>(
                "/api/clubs/" + Uri.EscapeDataString(clubId) +
                "/leaderboards/templates");

        if (response == null)
            throw new InvalidOperationException(
                "Leaderboard templates response was empty.");

        return response;
    }


    public async UniTask<CreateClubUnionResponse> CreateClubUnionAsync(
    string clubId,
    string name)
    {
        if (_api == null)
            throw new InvalidOperationException("ApiClient is missing.");

        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");

        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Union name is required.");

        var request = new CreateClubUnionRequest
        {
            ClubId = clubId,
            Name = name.Trim()
        };

        var response =
            await _api.Post<CreateClubUnionResponse>(
                "/api/unions",
                request);

        if (response == null ||
            response.Union == null ||
            string.IsNullOrWhiteSpace(response.Union.Id))
        {
            throw new InvalidOperationException(
                "The server did not return a union ID.");
        }

        return response;
    }


    public async UniTask<JoinClubUnionResponse> JoinClubUnionAsync(
    string unionCode,
    string clubId)
    {
        if (_api == null)
            throw new InvalidOperationException("API client is missing.");

        if (string.IsNullOrWhiteSpace(unionCode))
            throw new ArgumentException("Union code is required.");

        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");

        string code = Uri.EscapeDataString(unionCode.Trim());

        var request = new JoinClubUnionRequest
        {
            ClubId = clubId.Trim()
        };

        var response = await _api.Post<JoinClubUnionResponse>(
            "/api/unions/" + code + "/join",
            request);

        if (response == null ||
            response.Union == null ||
            string.IsNullOrWhiteSpace(response.Union.Id))
        {
            throw new InvalidOperationException(
                "Join union response was empty.");
        }

        return response;
    }



    public async UniTask<ClubUnionDetailResponse> GetUnionDetailAsync(
    string unionCode)
    {
        if (_api == null)
            throw new InvalidOperationException("API client is missing.");

        if (string.IsNullOrWhiteSpace(unionCode))
            throw new ArgumentException("Union code is required.");

        string code = Uri.EscapeDataString(unionCode.Trim());

        var response = await _api.Get<ClubUnionDetailResponse>(
            "/api/unions/" + code);

        if (response == null ||
            response.Union == null ||
            string.IsNullOrWhiteSpace(response.Union.Id))
        {
            throw new InvalidOperationException(
                "Union detail response was empty.");
        }

        return response;
    }

    public async UniTask<LeaveClubUnionResponse> LeaveClubUnionAsync(
        string clubId)
    {
        if (_api == null)
            throw new InvalidOperationException("API client is missing.");

        if (string.IsNullOrWhiteSpace(clubId))
            throw new ArgumentException("Club ID is required.");

        string id = Uri.EscapeDataString(clubId.Trim());

        var response = await _api.Post<LeaveClubUnionResponse>(
            "/api/clubs/" + id + "/leave-union",
            new { });

        if (response == null ||
            !response.Left ||
            !string.Equals(
                response.ClubId,
                clubId.Trim(),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The server did not confirm leaving the union.");
        }

        return response;
    }
}
