using DeviceShare.Security;

namespace DeviceShare.Tests;

public sealed class PairingCodeTests
{
    private const string A = "F072848EEAE7A1035888550B25B0E481206356D3D04D1DEC123632852178BF7F";
    private const string B = "0A1B2C3D4E5F60718293A4B5C6D7E8F90A1B2C3D4E5F60718293A4B5C6D7E8F9";
    private const string C = "1111111111111111111111111111111111111111111111111111111111111111";

    [Fact]
    public void IsSixDigits()
    {
        Assert.Matches("^[0-9]{6}$", PairingCode.Compute(A, B));
    }

    [Fact]
    public void IsDeterministic()
    {
        Assert.Equal(PairingCode.Compute(A, B), PairingCode.Compute(A, B));
    }

    [Fact]
    public void IsOrderIndependent()
    {
        Assert.Equal(PairingCode.Compute(A, B), PairingCode.Compute(B, A));
    }

    [Fact]
    public void IsCaseInsensitive()
    {
        Assert.Equal(PairingCode.Compute(A, B), PairingCode.Compute(A.ToLowerInvariant(), B));
    }

    [Fact]
    public void DiffersForDifferentPeer()
    {
        Assert.NotEqual(PairingCode.Compute(A, B), PairingCode.Compute(A, C));
    }

    [Fact]
    public void Format_SplitsIntoTwoGroups()
    {
        Assert.Equal("012 345", PairingCode.Format("012345"));
    }
}
