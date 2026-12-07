using Jellyfin.Plugin.WatchOrder.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.WatchOrder.ScheduledTasks;

/// <summary>
/// Dashboard &gt; Scheduled Tasks entry that checks orders imported from a link for a newer version there. Runs daily
/// unless turned off in the plugin's settings, and can be run by hand. It only looks: updating is the admin's choice.
/// </summary>
public class CheckOrderUpdatesTask : IScheduledTask
{
    private readonly OrderUpdates _updates;

    public CheckOrderUpdatesTask(OrderUpdates updates)
    {
        _updates = updates;
    }

    /// <inheritdoc />
    public string Name => "Check watch orders for updates";

    /// <inheritdoc />
    public string Key => "WatchOrderCheckUpdates";

    /// <inheritdoc />
    public string Description => "Checks each watch order imported from a link, or from a file that names its source, for a newer version there. Updating is left to you, in the Watch Order dashboard.";

    /// <inheritdoc />
    public string Category => "Watch Order";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Plugin.Instance?.Configuration.CheckLinkedOrders == false)
        {
            progress.Report(100);
            return;
        }

        await _updates.CheckAllAsync(progress, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.IntervalTrigger,
            IntervalTicks = TimeSpan.FromHours(24).Ticks
        };
    }
}
