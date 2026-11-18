namespace NMUVpn.Services;

public sealed class VpnOperationException : Exception
{
    public VpnOperationException(string message) : base(message)
    {
    }
}
