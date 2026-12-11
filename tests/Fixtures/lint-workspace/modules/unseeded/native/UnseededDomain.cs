using RustyTales.Sdk;

namespace Unseeded.Native;

/// <summary>A domain breaking the determinism lint on purpose: an unseeded random and the wall clock.</summary>
public sealed class UnseededDomain : ITalesDomain
{
    public string Id => "unseeded";

    public string Description => $"Rolled {new Random().Next(6)} at {DateTime.Now:t}.";

    public void Register(DomainRegistration domain)
    {
    }
}
