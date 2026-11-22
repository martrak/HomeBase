namespace Homebase.Host.Web;

/// <summary>An error with the HTTP status to answer with; its message is shown to the user. <see cref="Code"/>, when
/// set, is a fixed word the page can act on (a sign-in that failed sends only that back).</summary>
public sealed class ApiException(int status, string message, string? code = null) : Exception(message)
{
    public int Status { get; } = status;
    public string? Code { get; } = code;
}
