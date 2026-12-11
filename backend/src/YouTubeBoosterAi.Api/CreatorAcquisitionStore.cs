using System.Collections.Concurrent;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace YouTubeBoosterAi.Api;

public interface ICreatorAcquisitionStore
{
    Task UpsertProspectAsync(AcqProspectRecord prospect, CancellationToken cancellationToken);
    Task<AcqProspectRecord?> GetProspectAsync(string prospectId, CancellationToken cancellationToken);
    Task<AcqProspectRecord?> GetByTokenAsync(string token, CancellationToken cancellationToken);
    Task<AcqProspectRecord?> GetByEmailAsync(string email, CancellationToken cancellationToken);
    Task<AcqProspectRecord?> GetBySesMessageIdAsync(string sesMessageId, CancellationToken cancellationToken);
    Task<AcqProspectRecord?> FindDuplicateAsync(string? channelId, string? channelUrl, string? handle, string? email, CancellationToken cancellationToken);
    Task<IReadOnlyList<AcqProspectRecord>> ListProspectsAsync(CancellationToken cancellationToken);
    Task SaveApprovalAsync(AcqApprovalRecord approval, CancellationToken cancellationToken);
    Task<AcqApprovalRecord?> GetApprovalAsync(string approvalId, CancellationToken cancellationToken);
    Task<bool> TryClaimIdempotencyAsync(string key, CancellationToken cancellationToken);
    Task<bool> IdempotencyKeyExistsAsync(string key, CancellationToken cancellationToken);
    Task ReleaseIdempotencyAsync(string key, CancellationToken cancellationToken);
    /// <summary>Claim all keys or none. Rolls back partial claims on failure.</summary>
    Task<bool> TryClaimIdempotencyKeysAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken);
    /// <summary>
    /// Orphan repair: delete then put each key without condition_not_exists so a stuck
    /// ACQIDEMPOTENCY row cannot permanently block an eligible send after release.
    /// </summary>
    Task ForceClaimIdempotencyKeysAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken);
    Task SaveCampaignFlagsAsync(string campaign, bool marketingSendingEnabled, bool complaintPause, CancellationToken cancellationToken);
    Task<(bool SendingEnabled, bool ComplaintPause)> GetCampaignFlagsAsync(string campaign, CancellationToken cancellationToken);
    Task<DateTimeOffset?> GetPauseStartedAtAsync(string campaign, CancellationToken cancellationToken);
    Task SaveDeliverabilitySnapshotAsync(string campaign, AcqDeliverabilitySnapshot snapshot, CancellationToken cancellationToken);
    Task<AcqDeliverabilitySnapshot?> GetDeliverabilitySnapshotAsync(string campaign, CancellationToken cancellationToken);
    Task SaveAdminActionAsync(string campaign, string action, string actor, string detailJson, CancellationToken cancellationToken);
    Task<AcqRampPersist> GetRampAsync(string campaign, CancellationToken cancellationToken);
    Task SaveRampAsync(string campaign, AcqRampPersist ramp, CancellationToken cancellationToken);
    Task<AcqControlledRecoveryState?> GetControlledRecoveryAsync(string campaign, CancellationToken cancellationToken);
    Task SaveControlledRecoveryAsync(string campaign, AcqControlledRecoveryState recovery, CancellationToken cancellationToken);
    Task<AcqSesLedgerCounts> GetSesLedgerCountsAsync(CancellationToken cancellationToken);
    Task SaveCohortRunAsync(string campaign, string runId, string json, CancellationToken cancellationToken);
    Task<string?> GetCohortRunAsync(string campaign, string runId, CancellationToken cancellationToken);
}

public sealed class InMemoryCreatorAcquisitionStore : ICreatorAcquisitionStore
{
    private readonly ConcurrentDictionary<string, AcqProspectRecord> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AcqApprovalRecord> _approvals = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _idempotency = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (bool Sending, bool Pause, DateTimeOffset? PauseStartedAt)> _flags = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AcqRampPersist> _ramps = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AcqControlledRecoveryState> _recovery = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _cohorts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AcqDeliverabilitySnapshot> _health = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _adminActions = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, string> _bySesMessageId = new(StringComparer.OrdinalIgnoreCase);

    public Task UpsertProspectAsync(AcqProspectRecord prospect, CancellationToken cancellationToken)
    {
        _byId[prospect.ProspectId] = prospect;
        var mid = NormalizeSesMessageId(prospect.LastSesMessageId);
        if (!string.IsNullOrWhiteSpace(mid))
            _bySesMessageId[mid] = prospect.ProspectId;
        return Task.CompletedTask;
    }

    public Task<AcqProspectRecord?> GetProspectAsync(string prospectId, CancellationToken cancellationToken)
    {
        _byId.TryGetValue(prospectId, out var row);
        return Task.FromResult(row);
    }

    public Task<AcqProspectRecord?> GetByTokenAsync(string token, CancellationToken cancellationToken) =>
        Task.FromResult(_byId.Values.FirstOrDefault(p => string.Equals(p.OpaqueToken, token, StringComparison.OrdinalIgnoreCase)));

    public Task<AcqProspectRecord?> GetByEmailAsync(string email, CancellationToken cancellationToken)
    {
        var key = email.Trim().ToLowerInvariant();
        return Task.FromResult(_byId.Values.FirstOrDefault(p =>
            string.Equals(p.PublicBusinessEmail?.Trim(), key, StringComparison.OrdinalIgnoreCase)));
    }

    public Task<AcqProspectRecord?> GetBySesMessageIdAsync(string sesMessageId, CancellationToken cancellationToken)
    {
        var mid = NormalizeSesMessageId(sesMessageId);
        if (string.IsNullOrWhiteSpace(mid))
            return Task.FromResult<AcqProspectRecord?>(null);
        if (_bySesMessageId.TryGetValue(mid, out var id) && _byId.TryGetValue(id, out var row))
            return Task.FromResult<AcqProspectRecord?>(row);
        return Task.FromResult(_byId.Values.FirstOrDefault(p =>
            string.Equals(NormalizeSesMessageId(p.LastSesMessageId), mid, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Strip optional @email.amazonses.com suffix; compare case-insensitively via callers.</summary>
    public static string NormalizeSesMessageId(string? messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId)) return "";
        var id = messageId.Trim();
        var at = id.IndexOf('@');
        if (at > 0) id = id[..at];
        return id;
    }

    public Task<AcqProspectRecord?> FindDuplicateAsync(string? channelId, string? channelUrl, string? handle, string? email, CancellationToken cancellationToken)
    {
        foreach (var p in _byId.Values)
        {
            if (!string.IsNullOrWhiteSpace(channelId) && string.Equals(p.ChannelId, channelId, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult<AcqProspectRecord?>(p);
            if (!string.IsNullOrWhiteSpace(handle) && string.Equals(NormalizeHandle(p.Handle), NormalizeHandle(handle), StringComparison.OrdinalIgnoreCase))
                return Task.FromResult<AcqProspectRecord?>(p);
            if (!string.IsNullOrWhiteSpace(channelUrl) && CanonicalUrl(p.ChannelUrl) == CanonicalUrl(channelUrl))
                return Task.FromResult<AcqProspectRecord?>(p);
            if (EmailAddressHelpers.LooksLikeEmail(email) &&
                string.Equals(p.PublicBusinessEmail?.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase))
                return Task.FromResult<AcqProspectRecord?>(p);
        }
        return Task.FromResult<AcqProspectRecord?>(null);
    }

    public Task<IReadOnlyList<AcqProspectRecord>> ListProspectsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AcqProspectRecord>>(_byId.Values.OrderByDescending(p => p.PriorityScore).ToArray());

    public Task SaveApprovalAsync(AcqApprovalRecord approval, CancellationToken cancellationToken)
    {
        _approvals[approval.ApprovalId] = approval;
        return Task.CompletedTask;
    }

    public Task<AcqApprovalRecord?> GetApprovalAsync(string approvalId, CancellationToken cancellationToken)
    {
        _approvals.TryGetValue(approvalId, out var row);
        return Task.FromResult(row);
    }

    public Task<bool> TryClaimIdempotencyAsync(string key, CancellationToken cancellationToken) =>
        Task.FromResult(_idempotency.TryAdd(key, 1));

    public Task<bool> IdempotencyKeyExistsAsync(string key, CancellationToken cancellationToken) =>
        Task.FromResult(_idempotency.ContainsKey(key));

    public Task ReleaseIdempotencyAsync(string key, CancellationToken cancellationToken)
    {
        _idempotency.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public async Task<bool> TryClaimIdempotencyKeysAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        if (keys.Count == 0) return true;
        var claimed = new List<string>();
        foreach (var key in keys.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!await TryClaimIdempotencyAsync(key, cancellationToken))
            {
                foreach (var prior in claimed)
                    await ReleaseIdempotencyAsync(prior, cancellationToken);
                return false;
            }
            claimed.Add(key);
        }
        return true;
    }

    public async Task ForceClaimIdempotencyKeysAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        foreach (var key in keys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await ReleaseIdempotencyAsync(key, cancellationToken);
            _idempotency[key] = 1;
        }
        await Task.CompletedTask;
    }

    public Task SaveCampaignFlagsAsync(string campaign, bool marketingSendingEnabled, bool complaintPause, CancellationToken cancellationToken)
    {
        DateTimeOffset? started = null;
        if (_flags.TryGetValue(campaign, out var prior))
            started = prior.PauseStartedAt;
        if (complaintPause && started is null)
            started = DateTimeOffset.UtcNow;
        if (!complaintPause)
            started = null;
        _flags[campaign] = (marketingSendingEnabled, complaintPause, started);
        return Task.CompletedTask;
    }

    public Task<(bool SendingEnabled, bool ComplaintPause)> GetCampaignFlagsAsync(string campaign, CancellationToken cancellationToken)
    {
        if (_flags.TryGetValue(campaign, out var v)) return Task.FromResult((v.Sending, v.Pause));
        return Task.FromResult((false, false));
    }

    public Task<DateTimeOffset?> GetPauseStartedAtAsync(string campaign, CancellationToken cancellationToken)
    {
        if (_flags.TryGetValue(campaign, out var v)) return Task.FromResult(v.PauseStartedAt);
        return Task.FromResult<DateTimeOffset?>(null);
    }

    public Task SaveDeliverabilitySnapshotAsync(string campaign, AcqDeliverabilitySnapshot snapshot, CancellationToken cancellationToken)
    {
        _health[campaign] = snapshot;
        return Task.CompletedTask;
    }

    public Task<AcqDeliverabilitySnapshot?> GetDeliverabilitySnapshotAsync(string campaign, CancellationToken cancellationToken)
    {
        if (_health.TryGetValue(campaign, out var snap)) return Task.FromResult<AcqDeliverabilitySnapshot?>(snap);
        return Task.FromResult<AcqDeliverabilitySnapshot?>(null);
    }

    public Task SaveAdminActionAsync(string campaign, string action, string actor, string detailJson, CancellationToken cancellationToken)
    {
        _adminActions[$"{campaign}#{DateTimeOffset.UtcNow:O}#{action}"] =
            JsonSerializer.Serialize(new { campaign, action, actor, detailJson, at = DateTimeOffset.UtcNow }, AcqJson.Options);
        return Task.CompletedTask;
    }

    public Task<AcqRampPersist> GetRampAsync(string campaign, CancellationToken cancellationToken)
    {
        if (_ramps.TryGetValue(campaign, out var ramp)) return Task.FromResult(ramp);
        return Task.FromResult(new AcqRampPersist(OutreachPolicy.DefaultDailyLimit, 0, null, null));
    }

    public Task SaveRampAsync(string campaign, AcqRampPersist ramp, CancellationToken cancellationToken)
    {
        _ramps[campaign] = ramp;
        return Task.CompletedTask;
    }

    public Task<AcqControlledRecoveryState?> GetControlledRecoveryAsync(string campaign, CancellationToken cancellationToken)
    {
        _recovery.TryGetValue(campaign, out var state);
        return Task.FromResult<AcqControlledRecoveryState?>(state);
    }

    public Task SaveControlledRecoveryAsync(string campaign, AcqControlledRecoveryState recovery, CancellationToken cancellationToken)
    {
        _recovery[campaign] = recovery;
        return Task.CompletedTask;
    }

    public Task<AcqSesLedgerCounts> GetSesLedgerCountsAsync(CancellationToken cancellationToken)
    {
        var delivered = 0;
        var bounced = 0;
        var complained = 0;
        var init = 0;
        var fu1 = 0;
        var fu2 = 0;
        foreach (var k in _idempotency.Keys)
        {
            if (k.StartsWith("ses:", StringComparison.OrdinalIgnoreCase))
            {
                if (k.EndsWith(":delivery", StringComparison.OrdinalIgnoreCase)) delivered++;
                else if (k.EndsWith(":bounce", StringComparison.OrdinalIgnoreCase)) bounced++;
                else if (k.EndsWith(":complaint", StringComparison.OrdinalIgnoreCase)) complained++;
            }
            else if (k.StartsWith("acq:initial:", StringComparison.OrdinalIgnoreCase) && !k.Contains(":ch:", StringComparison.OrdinalIgnoreCase))
                init++;
            else if (k.StartsWith("acq:fu1:", StringComparison.OrdinalIgnoreCase) && !k.Contains(":ch:", StringComparison.OrdinalIgnoreCase))
                fu1++;
            else if (k.StartsWith("acq:fu2:", StringComparison.OrdinalIgnoreCase) && !k.Contains(":ch:", StringComparison.OrdinalIgnoreCase))
                fu2++;
        }
        return Task.FromResult(new AcqSesLedgerCounts(_bySesMessageId.Count, delivered, bounced, complained, init, fu1, fu2));
    }

    public Task SaveCohortRunAsync(string campaign, string runId, string json, CancellationToken cancellationToken)
    {
        _cohorts[$"{campaign}#{runId}"] = json;
        return Task.CompletedTask;
    }

    public Task<string?> GetCohortRunAsync(string campaign, string runId, CancellationToken cancellationToken)
    {
        _cohorts.TryGetValue($"{campaign}#{runId}", out var json);
        return Task.FromResult<string?>(json);
    }

    public static string NormalizeHandle(string? handle) =>
        (handle ?? "").Trim().TrimStart('@').ToLowerInvariant();

    public static string CanonicalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        var t = url.Trim().TrimEnd('/').ToLowerInvariant();
        t = t.Replace("https://www.youtube.com", "https://youtube.com", StringComparison.Ordinal);
        return t;
    }
}

public sealed class DynamoCreatorAcquisitionStore : ICreatorAcquisitionStore
{
    private readonly IAmazonDynamoDB _db;
    private readonly IConfiguration _configuration;

    public DynamoCreatorAcquisitionStore(IAmazonDynamoDB db, IConfiguration configuration)
    {
        _db = db;
        _configuration = configuration;
    }

    private string Table => _configuration["Storage:SupportTable"] ?? "ybai-support";

    public async Task UpsertProspectAsync(AcqProspectRecord prospect, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(prospect, AcqJson.Options);
        await _db.PutItemAsync(new PutItemRequest
        {
            TableName = Table,
            Item = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQPROSPECT#{prospect.ProspectId}"),
                ["sk"] = S("META"),
                ["payload"] = S(json),
                ["token"] = S(prospect.OpaqueToken),
                ["email"] = S(prospect.PublicBusinessEmail?.Trim().ToLowerInvariant() ?? ""),
                ["handle"] = S(InMemoryCreatorAcquisitionStore.NormalizeHandle(prospect.Handle)),
                ["channelId"] = S(prospect.ChannelId ?? "")
            }
        }, cancellationToken);
        if (!string.IsNullOrWhiteSpace(prospect.OpaqueToken))
        {
            await _db.PutItemAsync(new PutItemRequest
            {
                TableName = Table,
                Item = new Dictionary<string, AttributeValue>
                {
                    ["pk"] = S($"ACQTOKEN#{prospect.OpaqueToken}"),
                    ["sk"] = S("META"),
                    ["prospectId"] = S(prospect.ProspectId)
                }
            }, cancellationToken);
        }
        var mid = InMemoryCreatorAcquisitionStore.NormalizeSesMessageId(prospect.LastSesMessageId);
        if (!string.IsNullOrWhiteSpace(mid))
        {
            await _db.PutItemAsync(new PutItemRequest
            {
                TableName = Table,
                Item = new Dictionary<string, AttributeValue>
                {
                    ["pk"] = S($"ACQSESMSG#{mid}"),
                    ["sk"] = S("META"),
                    ["prospectId"] = S(prospect.ProspectId)
                }
            }, cancellationToken);
        }
    }

    public async Task<AcqProspectRecord?> GetProspectAsync(string prospectId, CancellationToken cancellationToken)
    {
        var res = await _db.GetItemAsync(new GetItemRequest
        {
            TableName = Table,
            Key = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQPROSPECT#{prospectId}"),
                ["sk"] = S("META")
            }
        }, cancellationToken);
        return ReadProspect(res.Item);
    }

    public async Task<AcqProspectRecord?> GetByTokenAsync(string token, CancellationToken cancellationToken)
    {
        var map = await _db.GetItemAsync(new GetItemRequest
        {
            TableName = Table,
            Key = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQTOKEN#{token}"),
                ["sk"] = S("META")
            }
        }, cancellationToken);
        var id = map.Item?.GetValueOrDefault("prospectId")?.S;
        if (string.IsNullOrWhiteSpace(id)) return null;
        return await GetProspectAsync(id, cancellationToken);
    }

    public async Task<AcqProspectRecord?> GetByEmailAsync(string email, CancellationToken cancellationToken)
    {
        var key = email.Trim().ToLowerInvariant();
        var all = await ListProspectsAsync(cancellationToken);
        return all.FirstOrDefault(p => string.Equals(p.PublicBusinessEmail?.Trim(), key, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<AcqProspectRecord?> GetBySesMessageIdAsync(string sesMessageId, CancellationToken cancellationToken)
    {
        var mid = InMemoryCreatorAcquisitionStore.NormalizeSesMessageId(sesMessageId);
        if (string.IsNullOrWhiteSpace(mid)) return null;
        var map = await _db.GetItemAsync(new GetItemRequest
        {
            TableName = Table,
            Key = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQSESMSG#{mid}"),
                ["sk"] = S("META")
            }
        }, cancellationToken);
        var id = map.Item?.GetValueOrDefault("prospectId")?.S;
        if (!string.IsNullOrWhiteSpace(id))
        {
            var byIndex = await GetProspectAsync(id, cancellationToken);
            if (byIndex is not null) return byIndex;
        }
        // Fallback for historical sends before ACQSESMSG index existed.
        var all = await ListProspectsAsync(cancellationToken);
        return all.FirstOrDefault(p =>
            string.Equals(
                InMemoryCreatorAcquisitionStore.NormalizeSesMessageId(p.LastSesMessageId),
                mid,
                StringComparison.OrdinalIgnoreCase));
    }

    public async Task<AcqProspectRecord?> FindDuplicateAsync(string? channelId, string? channelUrl, string? handle, string? email, CancellationToken cancellationToken)
    {
        var all = await ListProspectsAsync(cancellationToken);
        foreach (var p in all)
        {
            if (!string.IsNullOrWhiteSpace(channelId) && string.Equals(p.ChannelId, channelId, StringComparison.OrdinalIgnoreCase))
                return p;
            if (!string.IsNullOrWhiteSpace(handle) &&
                string.Equals(InMemoryCreatorAcquisitionStore.NormalizeHandle(p.Handle), InMemoryCreatorAcquisitionStore.NormalizeHandle(handle), StringComparison.OrdinalIgnoreCase))
                return p;
            if (!string.IsNullOrWhiteSpace(channelUrl) &&
                InMemoryCreatorAcquisitionStore.CanonicalUrl(p.ChannelUrl) == InMemoryCreatorAcquisitionStore.CanonicalUrl(channelUrl))
                return p;
            if (EmailAddressHelpers.LooksLikeEmail(email) &&
                string.Equals(p.PublicBusinessEmail?.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase))
                return p;
        }
        return null;
    }

    public async Task<IReadOnlyList<AcqProspectRecord>> ListProspectsAsync(CancellationToken cancellationToken)
    {
        var items = new List<AcqProspectRecord>();
        Dictionary<string, AttributeValue>? startKey = null;
        do
        {
            var res = await _db.ScanAsync(new ScanRequest
            {
                TableName = Table,
                FilterExpression = "begins_with(pk, :p) AND sk = :sk",
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    [":p"] = S("ACQPROSPECT#"),
                    [":sk"] = S("META")
                },
                ExclusiveStartKey = startKey
            }, cancellationToken);
            items.AddRange(res.Items.Select(ReadProspect).OfType<AcqProspectRecord>());
            startKey = res.LastEvaluatedKey is { Count: > 0 } lek ? lek : null;
        } while (startKey is not null);
        return items.OrderByDescending(p => p.PriorityScore).ToArray();
    }

    public async Task SaveApprovalAsync(AcqApprovalRecord approval, CancellationToken cancellationToken)
    {
        await _db.PutItemAsync(new PutItemRequest
        {
            TableName = Table,
            Item = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQAPPROVAL#{approval.ApprovalId}"),
                ["sk"] = S("META"),
                ["payload"] = S(JsonSerializer.Serialize(approval, AcqJson.Options))
            }
        }, cancellationToken);
    }

    public async Task<AcqApprovalRecord?> GetApprovalAsync(string approvalId, CancellationToken cancellationToken)
    {
        var res = await _db.GetItemAsync(new GetItemRequest
        {
            TableName = Table,
            Key = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQAPPROVAL#{approvalId}"),
                ["sk"] = S("META")
            }
        }, cancellationToken);
        var json = res.Item?.GetValueOrDefault("payload")?.S;
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<AcqApprovalRecord>(json, AcqJson.Options);
    }

    public async Task<bool> TryClaimIdempotencyAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            await _db.PutItemAsync(new PutItemRequest
            {
                TableName = Table,
                Item = new Dictionary<string, AttributeValue>
                {
                    ["pk"] = S($"ACQIDEMPOTENCY#{key}"),
                    ["sk"] = S("META"),
                    ["createdAt"] = S(DateTimeOffset.UtcNow.ToString("O"))
                },
                ConditionExpression = "attribute_not_exists(pk)"
            }, cancellationToken);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    public async Task<bool> IdempotencyKeyExistsAsync(string key, CancellationToken cancellationToken)
    {
        var res = await _db.GetItemAsync(new GetItemRequest
        {
            TableName = Table,
            Key = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQIDEMPOTENCY#{key}"),
                ["sk"] = S("META")
            }
        }, cancellationToken);
        return res.Item is { Count: > 0 };
    }

    public async Task ReleaseIdempotencyAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            await _db.DeleteItemAsync(new DeleteItemRequest
            {
                TableName = Table,
                Key = new Dictionary<string, AttributeValue>
                {
                    ["pk"] = S($"ACQIDEMPOTENCY#{key}"),
                    ["sk"] = S("META")
                }
            }, cancellationToken);
        }
        catch (AmazonDynamoDBException)
        {
            // Older role policies omitted DeleteItem; ForceClaim Put-overwrite covers orphans.
        }
    }

    public async Task<bool> TryClaimIdempotencyKeysAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        if (keys.Count == 0) return true;
        var distinct = keys.Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var claimed = new List<string>();
        foreach (var key in distinct)
        {
            if (!await TryClaimIdempotencyAsync(key, cancellationToken))
            {
                foreach (var prior in claimed)
                    await ReleaseIdempotencyAsync(prior, cancellationToken);
                return false;
            }
            claimed.Add(key);
        }
        return true;
    }

    public async Task ForceClaimIdempotencyKeysAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        // Put without condition_not_exists overwrites orphans. Do not DeleteItem here —
        // production Lambda historically lacked dynamodb:DeleteItem on ybai-support.
        var distinct = keys.Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var key in distinct)
        {
            await _db.PutItemAsync(new PutItemRequest
            {
                TableName = Table,
                Item = new Dictionary<string, AttributeValue>
                {
                    ["pk"] = S($"ACQIDEMPOTENCY#{key}"),
                    ["sk"] = S("META"),
                    ["createdAt"] = S(DateTimeOffset.UtcNow.ToString("O")),
                    ["reclaimed"] = S("orphan")
                }
            }, cancellationToken);
        }
    }

    public async Task SaveCampaignFlagsAsync(string campaign, bool marketingSendingEnabled, bool complaintPause, CancellationToken cancellationToken)
    {
        var existing = await _db.GetItemAsync(new GetItemRequest
        {
            TableName = Table,
            Key = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQFLAGS#{campaign}"),
                ["sk"] = S("META")
            }
        }, cancellationToken);
        var priorPause = string.Equals(existing.Item?.GetValueOrDefault("pause")?.S, "true", StringComparison.OrdinalIgnoreCase);
        var pauseStarted = existing.Item?.GetValueOrDefault("pauseStartedAt")?.S;
        if (complaintPause && !priorPause)
            pauseStarted = DateTimeOffset.UtcNow.ToString("O");
        if (!complaintPause)
            pauseStarted = null;

        var item = new Dictionary<string, AttributeValue>
        {
            ["pk"] = S($"ACQFLAGS#{campaign}"),
            ["sk"] = S("META"),
            ["sending"] = S(marketingSendingEnabled ? "true" : "false"),
            ["pause"] = S(complaintPause ? "true" : "false")
        };
        if (!string.IsNullOrWhiteSpace(pauseStarted))
            item["pauseStartedAt"] = S(pauseStarted);

        await _db.PutItemAsync(new PutItemRequest
        {
            TableName = Table,
            Item = item
        }, cancellationToken);
    }

    public async Task<(bool SendingEnabled, bool ComplaintPause)> GetCampaignFlagsAsync(string campaign, CancellationToken cancellationToken)
    {
        var res = await _db.GetItemAsync(new GetItemRequest
        {
            TableName = Table,
            Key = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQFLAGS#{campaign}"),
                ["sk"] = S("META")
            }
        }, cancellationToken);
        var sending = string.Equals(res.Item?.GetValueOrDefault("sending")?.S, "true", StringComparison.OrdinalIgnoreCase);
        var pause = string.Equals(res.Item?.GetValueOrDefault("pause")?.S, "true", StringComparison.OrdinalIgnoreCase);
        return (sending, pause);
    }

    public async Task<DateTimeOffset?> GetPauseStartedAtAsync(string campaign, CancellationToken cancellationToken)
    {
        var res = await _db.GetItemAsync(new GetItemRequest
        {
            TableName = Table,
            Key = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQFLAGS#{campaign}"),
                ["sk"] = S("META")
            }
        }, cancellationToken);
        var raw = res.Item?.GetValueOrDefault("pauseStartedAt")?.S;
        if (DateTimeOffset.TryParse(raw, out var at)) return at;
        return null;
    }

    public async Task SaveDeliverabilitySnapshotAsync(string campaign, AcqDeliverabilitySnapshot snapshot, CancellationToken cancellationToken)
    {
        await _db.PutItemAsync(new PutItemRequest
        {
            TableName = Table,
            Item = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQHEALTH#{campaign}"),
                ["sk"] = S("META"),
                ["payload"] = S(JsonSerializer.Serialize(snapshot, AcqJson.Options)),
                ["updatedAt"] = S(DateTimeOffset.UtcNow.ToString("O"))
            }
        }, cancellationToken);
    }

    public async Task<AcqDeliverabilitySnapshot?> GetDeliverabilitySnapshotAsync(string campaign, CancellationToken cancellationToken)
    {
        var res = await _db.GetItemAsync(new GetItemRequest
        {
            TableName = Table,
            Key = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQHEALTH#{campaign}"),
                ["sk"] = S("META")
            }
        }, cancellationToken);
        var json = res.Item?.GetValueOrDefault("payload")?.S;
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<AcqDeliverabilitySnapshot>(json, AcqJson.Options);
    }

    public async Task SaveAdminActionAsync(string campaign, string action, string actor, string detailJson, CancellationToken cancellationToken)
    {
        var id = $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}"[..24];
        await _db.PutItemAsync(new PutItemRequest
        {
            TableName = Table,
            Item = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQADMIN#{campaign}"),
                ["sk"] = S($"ACTION#{id}"),
                ["payload"] = S(JsonSerializer.Serialize(new
                {
                    campaign,
                    action,
                    actor,
                    detailJson,
                    at = DateTimeOffset.UtcNow
                }, AcqJson.Options))
            }
        }, cancellationToken);
    }

    public async Task<AcqRampPersist> GetRampAsync(string campaign, CancellationToken cancellationToken)
    {
        var res = await _db.GetItemAsync(new GetItemRequest
        {
            TableName = Table,
            Key = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQRAMP#{campaign}"),
                ["sk"] = S("META")
            }
        }, cancellationToken);
        var json = res.Item?.GetValueOrDefault("payload")?.S;
        if (string.IsNullOrWhiteSpace(json))
            return new AcqRampPersist(OutreachPolicy.DefaultDailyLimit, 0, null, null);
        return JsonSerializer.Deserialize<AcqRampPersist>(json, AcqJson.Options)
            ?? new AcqRampPersist(OutreachPolicy.DefaultDailyLimit, 0, null, null);
    }

    public async Task SaveRampAsync(string campaign, AcqRampPersist ramp, CancellationToken cancellationToken)
    {
        await _db.PutItemAsync(new PutItemRequest
        {
            TableName = Table,
            Item = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQRAMP#{campaign}"),
                ["sk"] = S("META"),
                ["payload"] = S(JsonSerializer.Serialize(ramp, AcqJson.Options))
            }
        }, cancellationToken);
    }

    public async Task<AcqControlledRecoveryState?> GetControlledRecoveryAsync(string campaign, CancellationToken cancellationToken)
    {
        var res = await _db.GetItemAsync(new GetItemRequest
        {
            TableName = Table,
            Key = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQRECOVERY#{campaign}"),
                ["sk"] = S("META")
            }
        }, cancellationToken);
        var json = res.Item?.GetValueOrDefault("payload")?.S;
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<AcqControlledRecoveryState>(json, AcqJson.Options);
    }

    public async Task SaveControlledRecoveryAsync(string campaign, AcqControlledRecoveryState recovery, CancellationToken cancellationToken)
    {
        await _db.PutItemAsync(new PutItemRequest
        {
            TableName = Table,
            Item = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQRECOVERY#{campaign}"),
                ["sk"] = S("META"),
                ["payload"] = S(JsonSerializer.Serialize(recovery, AcqJson.Options)),
                ["updatedAt"] = S(DateTimeOffset.UtcNow.ToString("O"))
            }
        }, cancellationToken);
    }

    public async Task<AcqSesLedgerCounts> GetSesLedgerCountsAsync(CancellationToken cancellationToken)
    {
        var sesMsgs = 0;
        var delivered = 0;
        var bounced = 0;
        var complained = 0;
        var init = 0;
        var fu1 = 0;
        var fu2 = 0;
        Dictionary<string, AttributeValue>? startKey = null;
        do
        {
            var res = await _db.ScanAsync(new ScanRequest
            {
                TableName = Table,
                FilterExpression = "begins_with(pk, :m) OR begins_with(pk, :s) OR begins_with(pk, :a)",
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    [":m"] = S("ACQSESMSG#"),
                    [":s"] = S("ACQIDEMPOTENCY#ses:"),
                    [":a"] = S("ACQIDEMPOTENCY#acq:")
                },
                ProjectionExpression = "pk",
                ExclusiveStartKey = startKey
            }, cancellationToken);
            foreach (var item in res.Items)
            {
                var pk = item.GetValueOrDefault("pk")?.S ?? "";
                if (pk.StartsWith("ACQSESMSG#", StringComparison.Ordinal))
                    sesMsgs++;
                else if (pk.StartsWith("ACQIDEMPOTENCY#ses:", StringComparison.Ordinal))
                {
                    if (pk.EndsWith(":delivery", StringComparison.OrdinalIgnoreCase)) delivered++;
                    else if (pk.EndsWith(":bounce", StringComparison.OrdinalIgnoreCase)) bounced++;
                    else if (pk.EndsWith(":complaint", StringComparison.OrdinalIgnoreCase)) complained++;
                }
                else if (pk.StartsWith("ACQIDEMPOTENCY#acq:initial:", StringComparison.Ordinal) && !pk.Contains(":ch:", StringComparison.OrdinalIgnoreCase))
                    init++;
                else if (pk.StartsWith("ACQIDEMPOTENCY#acq:fu1:", StringComparison.Ordinal) && !pk.Contains(":ch:", StringComparison.OrdinalIgnoreCase))
                    fu1++;
                else if (pk.StartsWith("ACQIDEMPOTENCY#acq:fu2:", StringComparison.Ordinal) && !pk.Contains(":ch:", StringComparison.OrdinalIgnoreCase))
                    fu2++;
            }
            startKey = res.LastEvaluatedKey is { Count: > 0 } lek ? lek : null;
        } while (startKey is not null);
        return new AcqSesLedgerCounts(sesMsgs, delivered, bounced, complained, init, fu1, fu2);
    }

    public async Task SaveCohortRunAsync(string campaign, string runId, string json, CancellationToken cancellationToken)
    {
        await _db.PutItemAsync(new PutItemRequest
        {
            TableName = Table,
            Item = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQRUN#{campaign}#{runId}"),
                ["sk"] = S("META"),
                ["payload"] = S(json ?? "{}")
            }
        }, cancellationToken);
    }

    public async Task<string?> GetCohortRunAsync(string campaign, string runId, CancellationToken cancellationToken)
    {
        var res = await _db.GetItemAsync(new GetItemRequest
        {
            TableName = Table,
            Key = new Dictionary<string, AttributeValue>
            {
                ["pk"] = S($"ACQRUN#{campaign}#{runId}"),
                ["sk"] = S("META")
            }
        }, cancellationToken);
        return res.Item?.GetValueOrDefault("payload")?.S;
    }

    private static AcqProspectRecord? ReadProspect(Dictionary<string, AttributeValue>? item)
    {
        var json = item?.GetValueOrDefault("payload")?.S;
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<AcqProspectRecord>(json, AcqJson.Options);
    }

    private static AttributeValue S(string v) => new() { S = v ?? "" };
}
