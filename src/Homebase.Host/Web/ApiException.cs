namespace Homebase.Host.Web;

/// <summary>An error with the HTTP status to answer with; its message is shown to the user.</summary>
public sealed class ApiException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
