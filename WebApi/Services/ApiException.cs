namespace WebApi.Services;

public sealed class ApiException : Exception
{
    public ApiException(int statusCode, string title, string? reason = null) : base(title)
    {
        StatusCode = statusCode;
        Reason = reason;
    }

    public int StatusCode { get; }
    public string? Reason { get; }
}
