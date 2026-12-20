using EtherBus.Core;
using Xunit;

namespace EtherBus.Tests;

public sealed class ServicePrivilegePolicyTests
{
    [Fact]
    public void RequiredPrivileges_ExcludeForgeryAndDebugPrivileges()
    {
        Assert.Empty(ServicePrivilegePolicy.RequiredPrivileges.Intersect(ServicePrivilegePolicy.ExcludedPrivileges));
        Assert.Contains("SeImpersonatePrivilege", ServicePrivilegePolicy.RequiredPrivileges);
        Assert.DoesNotContain("SeTcbPrivilege", ServicePrivilegePolicy.RequiredPrivileges);
        Assert.DoesNotContain("SeDebugPrivilege", ServicePrivilegePolicy.RequiredPrivileges);
    }

    [Fact]
    public void ToMultiSz_TerminatesEachNameAndTheList()
    {
        Assert.Equal("SeA\0SeB\0\0", ServicePrivilegePolicy.ToMultiSz(["SeA", "SeB"]));
        Assert.Equal("\0", ServicePrivilegePolicy.ToMultiSz([]));
    }

    [Fact]
    public void RequiredPrivileges_AreUniqueWellFormedNames()
    {
        Assert.Equal(ServicePrivilegePolicy.RequiredPrivileges.Count, ServicePrivilegePolicy.RequiredPrivileges.Distinct().Count());
        Assert.All(ServicePrivilegePolicy.RequiredPrivileges, p => Assert.Matches("^Se[A-Za-z]+Privilege$", p));
    }
}
