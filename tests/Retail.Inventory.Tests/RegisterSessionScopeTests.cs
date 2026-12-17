using System.Security.Claims;
using Grpc.Core;
using Xunit;

namespace Retail.Inventory.Tests;

public sealed class RegisterSessionScopeTests
{
    private static readonly Guid Own = Guid.Parse("01000000-0000-7000-8000-000000000001");
    private static readonly Guid Other = Guid.Parse("01000000-0000-7000-8000-000000000002");

    private static ClaimsPrincipal Session(bool pin, params string[] registers)
    {
        var claims = registers.Select(id => new Claim(IRegisterReceiptAuthority.RegisterClaim, id)).ToList();
        if (pin) claims.Add(new Claim(IRegisterReceiptAuthority.PinClaim, "true"));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private static void Denied(ClaimsPrincipal session, Guid requested, bool requireBound) =>
        Assert.Equal(StatusCode.PermissionDenied, Assert.Throws<RpcException>(
            () => RegisterSessionScope.Require(session, requested, requireBound)).StatusCode);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void EveryBoundSessionIsScopedRegardlessOfLoginOrOperation(bool pin, bool requireBound)
    {
        var session = Session(pin, Own.ToString("D"));
        Assert.Equal(Own, RegisterSessionScope.Require(session, Own, requireBound));
        Denied(session, Other, requireBound);
    }

    [Fact]
    public void UnscopedWorkplaceMustBePermittedByTheOperation()
    {
        var workplace = Session(false);
        Assert.Equal(Own, RegisterSessionScope.Require(workplace, Own, requireBound: false));
        Denied(workplace, Own, requireBound: true);
        Denied(Session(true), Own, requireBound: false);
    }

    [Fact]
    public void InvalidOrAmbiguousScopeNeverBecomesAnUnboundWorkplace()
    {
        Denied(Session(false, ""), Own, false);
        Denied(Session(false, Guid.Empty.ToString()), Guid.Empty, false);
        Denied(Session(false, Own.ToString(), Other.ToString()), Own, false);
    }
}
