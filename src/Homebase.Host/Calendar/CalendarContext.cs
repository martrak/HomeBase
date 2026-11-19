using Homebase.Core;
using Homebase.Data;
using Homebase.Host.Realtime;
using Homebase.Host.Web;

namespace Homebase.Host.Calendar;

/// <summary>
/// The current household's calendar for one request or job (scoped): the store, proposals and assistant tools,
/// built on first use. In a request, GET and HEAD open it read-only; anything else opens it for writing, which
/// locks the household until the request's endpoint returns (<see cref="CommitFilter"/>).
/// </summary>
public sealed class CalendarContext(HouseholdSession session, IChangeNotifier notifier, IHttpContextAccessor http)
{
    private ProposalService? _proposals;
    private AssistantTools? _tools;
    private ToolRunner? _runner;

    /// <summary>Opens for a write unless this is a GET/HEAD request. Jobs call <see cref="Open"/> themselves.</summary>
    public CalendarStore Store => session.IsOpen ? session.Store : Open(write: !IsReadRequest());

    public ProposalService Proposals => _proposals ??= new ProposalService(Store);
    public AssistantTools Tools => _tools ??= new AssistantTools(Store, Proposals);
    public ToolRunner Runner => _runner ??= new ToolRunner(Tools.All);

    public long HouseholdId => session.HouseholdId;

    public CalendarStore Open(bool write) => session.Open(write);

    /// <summary>Commits a write and tells open devices. Safe to call when nothing was opened.</summary>
    public async Task CommitAsync(CancellationToken ct = default)
    {
        var change = await session.CommitAsync(ct);
        if (change is not null) await notifier.NotifyAsync(change, ct);
    }

    private bool IsReadRequest()
    {
        var method = http.HttpContext?.Request.Method;
        return method is not null && (HttpMethods.IsGet(method) || HttpMethods.IsHead(method));
    }
}

/// <summary>
/// Commits the request's household write after the endpoint returns but before its result is written, so a
/// client never sees success for a write that didn't commit. An exception skips the commit; the session then
/// rolls back when the request's scope ends.
/// </summary>
public sealed class CommitFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var result = await next(context);
        var status = (result as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK;
        if (status < 400) await context.HttpContext.RequestServices.GetRequiredService<CalendarContext>().CommitAsync(context.HttpContext.RequestAborted);
        return result;
    }
}
