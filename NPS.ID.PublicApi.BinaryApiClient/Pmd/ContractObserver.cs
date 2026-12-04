using NPS.ID.PublicApi.BinaryApiClient.Recording;
using NPS.Intraday.Edge.PMD.V2;

namespace NPS.ID.PublicApi.BinaryApiClient.Pmd;

/// <summary>
/// Compares each contract frame with the cached previous version (call before <see cref="ContractCache.Apply"/>) and
/// records the contract lifecycle as facts:
/// <list type="bullet">
/// <item><c>contract.added</c> — contract first seen in a delta (created while subscribed)</item>
/// <item><c>contract.state-change</c> — per delivery area state transition (incl. area added / removed)</item>
/// </list>
/// and reports checks (<c>check.contract</c>): delta-before-snapshot, updated-at-regressed, redundant-update
/// (delta identical to the cached contract).
/// </summary>
public sealed class ContractObserver(ContractCache contracts, FrameRecorder recorder, CheckReporter checks, string conn = "PMD")
{
    private const string Area = "contract";

    private bool _snapshotSeen;
    private string? _wsSession;

    public void NewSession(string wsSession)
    {
        _wsSession = wsSession;
        _snapshotSeen = false;
    }

    public void Observe(ContractPayload payload)
    {
        if (payload.IsSnapshot) _snapshotSeen = true;
        else if (!_snapshotSeen)
            checks.Report(Area, "delta-before-snapshot", _wsSession, new { contracts = payload.Contracts.Select(c => c.ContractId) });

        foreach (var c in payload.Contracts)
        {
            var previous = contracts.Get(c.ContractId);

            if (previous is null)
            {
                if (!payload.IsSnapshot)
                    recorder.RecordControl(conn, "contract.added", _wsSession, new
                    {
                        contractId = c.ContractId, name = c.ContractName, product = c.ProductType.ToString(),
                        deliveryStart = Format.Time(c.DeliveryStartMs),
                        states = c.DeliveryAreaStates.Select(s => new { area = s.DeliveryAreaId, state = s.State.ToString() }),
                    });
                continue;
            }

            if (!payload.IsSnapshot && previous.Equals(c))
                checks.Report(Area, "redundant-update", _wsSession, new { contractId = c.ContractId, updatedAt = Format.Time(c.UpdatedAtMs) });

            if (c.UpdatedAtMs < previous.UpdatedAtMs)
                checks.Report(Area, "updated-at-regressed", _wsSession, new
                {
                    contractId = c.ContractId, updatedAt = Format.Time(c.UpdatedAtMs), previousUpdatedAt = Format.Time(previous.UpdatedAtMs),
                });

            RecordStateChanges(previous, c, payload.IsSnapshot);
        }
    }

    private void RecordStateChanges(Contract previous, Contract current, bool viaSnapshot)
    {
        var before = previous.DeliveryAreaStates.ToDictionary(s => s.DeliveryAreaId);
        var after = current.DeliveryAreaStates.ToDictionary(s => s.DeliveryAreaId);

        foreach (var area in before.Keys.Union(after.Keys).Order())
        {
            var from = before.GetValueOrDefault(area);
            var to = after.GetValueOrDefault(area);
            if (from?.State == to?.State && from?.OpenAtMs == to?.OpenAtMs && from?.ClosedAtMs == to?.ClosedAtMs) continue;

            recorder.RecordControl(conn, "contract.state-change", _wsSession, new
            {
                contractId = current.ContractId,
                name = current.ContractName,
                product = current.ProductType.ToString(),
                area,
                from = from?.State.ToString() ?? "(none)",
                to = to?.State.ToString() ?? "(removed)",
                openAt = to is null ? null : Format.Time(to.OpenAtMs),
                closedAt = to is null ? null : Format.Time(to.ClosedAtMs),
                updatedAt = Format.Time(current.UpdatedAtMs),
                deliveryStart = Format.Time(current.DeliveryStartMs),
                viaSnapshot, // true = change detected when re-subscribing, not as it happened
            });
        }
    }
}
