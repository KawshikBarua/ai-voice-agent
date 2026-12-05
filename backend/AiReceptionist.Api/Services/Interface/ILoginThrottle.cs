namespace AiReceptionist.Api.Services.Interface;

/// <summary>Counts failed sign-ins per account, which the per-IP limit cannot do on its own.</summary>
public interface ILoginThrottle
{
    bool IsLocked(string email);
    void RecordFailure(string email);
    void Reset(string email);
}
