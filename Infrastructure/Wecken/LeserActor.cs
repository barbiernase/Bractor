using Infrastructure.Lebenszyklus;
using Infrastructure.Projections;
using Microsoft.Extensions.Logging;
using Proto;

namespace Infrastructure.Wecken;

/// <summary>Ein <see cref="Logleser"/> als virtueller Cluster-Actor mit einer Adresse: geweckt vom Wecker am Commit (Weckplan) und vom Takt; höchstens ein Durchlauf zugleich, einer hinterher.</summary>
public abstract class LeserActor(Func<CancellationToken, Task> lauf, string name, ILogger? logger) : RahmenActor(logger)
{
    protected override Task BehandleAsync(IContext context)
    {
        if (context.Message is Wake)
        {
            if (context.Sender is not null) context.Respond(new WakeAck());
            Wecke(context, async stopp =>
            {
                try { await lauf(stopp); }
                catch (OperationCanceledException) when (stopp.IsCancellationRequested) { }
                catch (Exception ex) { logger?.LogWarning(ex, "[{Name}] Durchlauf gescheitert — der nächste Weckruf oder Takt macht weiter", name); }
            });
        }
        return Task.CompletedTask;
    }
}
