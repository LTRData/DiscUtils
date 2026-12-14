using System;
using DiscUtils.Core.WindowsSecurity;
using DiscUtils.Core.WindowsSecurity.AccessControl;

namespace LibraryTests.Security;


public class WinAclTests
{
    [Fact]
    public void InvalidAccountNamesIdentifyTheArgument()
    {
        // Null and whitespace represent different invalid inputs.
        Assert.Throws<ArgumentNullException>("name", () => new NTAccount(null!));
        Assert.Throws<ArgumentException>("name", () => new NTAccount("  "));
        Assert.Throws<ArgumentException>("accountName", () => new NTAccount("DOMAIN", "\t"));
        Assert.Equal(@"DOMAIN\A B", new NTAccount("DOMAIN", "A B").Value);
    }

    [Fact]
    public void CopyToReportsTheSuppliedIndexWhenThereIsInsufficientSpace()
    {
        var acl = new RawAcl(GenericAcl.AclRevision, 0);
        var array = new GenericAce[1];
        acl.CopyTo(array, array.Length);
        Assert.Throws<ArgumentOutOfRangeException>("index", () => acl.CopyTo(array, -1));
        var error = Assert.Throws<ArgumentOutOfRangeException>("index", () => acl.CopyTo(array, 2));
        Assert.Equal(2, error.ActualValue);
    }

    [Fact]
    public void SidTest()
    {
        var sid = new SecurityIdentifier("S-1-5-21-3445421715-2530590580-3149308974-500");
        var domain = sid.AccountDomainSid;
        Assert.Equal("S-1-5-21-3445421715-2530590580-3149308974", domain?.Value);

        Assert.Equal(500u, sid.AccountUserId);

        var subsid = domain?.CreateSubSid(500u);

        Assert.Equal(sid, subsid);
    }
}
