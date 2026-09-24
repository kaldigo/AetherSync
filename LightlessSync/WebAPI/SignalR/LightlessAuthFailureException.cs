using LightlessSync.WebAPI.SignalR.Utils;
using System.Net;

namespace LightlessSync.WebAPI.SignalR;

public class LightlessAuthFailureException : Exception
{
    public LightlessAuthFailureException(string reason) : this(reason,
        AuthFailureClassifier.FromResponse(HttpStatusCode.Unauthorized, reason))
    {
    }

    public LightlessAuthFailureException(string reason, AuthFailure failure, Exception? innerException = null)
        : base(reason, innerException)
    {
        Reason = reason;
        Failure = failure;
    }

    public string Reason { get; }
    public AuthFailure Failure { get; }
}
