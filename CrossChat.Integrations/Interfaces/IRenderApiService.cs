using CrossChat.Integrations.Services.Render;

namespace CrossChat.Integrations.Interfaces
{
	public interface IRenderApiService
	{
		bool IsConfigured { get; }
		Task<RenderWeeklySnapshot> CollectWeeklySnapshotAsync(DateTime? lastBandwidthSyncUtc, CancellationToken ct = default);
	}
}
