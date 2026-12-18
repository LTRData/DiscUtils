using System.IO;
using DiscUtils;
using DiscUtils.Core.WindowsSecurity.AccessControl;
using DiscUtils.Ntfs;

namespace LibraryTests.Ntfs;

public class GenericAccessInheritanceTest
{
    // Win32 file generic mapping, with mixed masks to catch dropped specific rights.
    [Theory]
    [InlineData("GR", 0x00120089)]
    [InlineData("GW", 0x00120116)]
    [InlineData("GX", 0x001200A0)]
    [InlineData("GA", 0x001F01FF)]
    [InlineData("GXGR", 0x001200A9)]
    [InlineData("GRSD", 0x00130089)]
    [InlineData("0xF1000000", 0x011F01FF)]
    [InlineData("FR", 0x00120089)]
    public void EffectiveMask(string rights, int expected)
    {
        var parent = new RawSecurityDescriptor($"O:SYG:BAD:(A;OICINP;{rights};;;BU)");
        var original = parent.GetSecurityDescriptorBinaryForm();

        foreach (var container in new[] { false, true })
        {
            var child = SecurityDescriptor.CalcNewObjectDescriptor(parent, container);
            var acl = Assert.IsType<RawAcl>(child.DiscretionaryAcl);
            Assert.Equal(1, acl.Count);
            var ace = Assert.IsType<CommonAce>(acl[0]);
            Assert.Equal(AceFlags.Inherited, ace.AceFlags);
            Assert.Equal(expected, ace.AccessMask);
        }

        Assert.Equal(original, parent.GetSecurityDescriptorBinaryForm());
    }

    [Fact]
    public void DirectoryPreservesGenericRightsForDescendants()
    {
        var parent = new RawSecurityDescriptor("O:SYG:BAD:(D;CI;GW;;;BU)(A;OICI;GA;;;SY)(A;OICI;FR;;;BA)S:(AU;OICISAFA;GR;;;WD)");
        const string Expected = "O:SYG:BAD:(D;ID;FW;;;BU)(D;CIIOID;GW;;;BU)(A;ID;FA;;;SY)(A;OICIIOID;GA;;;SY)"
            + "(A;OICIID;FR;;;BA)S:(AU;IDSAFA;FR;;;WD)(AU;OICIIOIDSAFA;GR;;;WD)";

        var child = SecurityDescriptor.CalcNewObjectDescriptor(parent, isContainer: true);
        Assert.Equal(Expected, child.GetSddlForm(AccessControlSections.All));
        var nested = SecurityDescriptor.CalcNewObjectDescriptor(child, isContainer: true);
        Assert.Equal(Expected, nested.GetSddlForm(AccessControlSections.All));

        var file = SecurityDescriptor.CalcNewObjectDescriptor(nested, isContainer: false);
        var acl = Assert.IsType<RawAcl>(file.DiscretionaryAcl);
        Assert.Equal(2, acl.Count);
        Assert.Equal(0x001F01FF, Assert.IsType<CommonAce>(acl[0]).AccessMask);
        Assert.Equal(0x00120089, Assert.IsType<CommonAce>(acl[1]).AccessMask);
    }

    [Fact]
    public void FilePersistsMappedRightsUnlessExplicitlySupplied()
    {
        using var image = new MemoryStream();
        var inherited = Path.Combine("parent", "inherited");
        var supplied = Path.Combine("parent", "supplied");
        var parent = new RawSecurityDescriptor("O:SYG:BAD:(A;OICI;GA;;;SY)(A;OICI;GXGR;;;BU)S:(AU;OISA;GW;;;WD)");
        var descriptor = new RawSecurityDescriptor("O:SYG:BAD:(A;;GA;;;BA)");

        using (var ntfs = NtfsTestVolume.Format(image))
        {
            IFileSystem fs = ntfs;
            fs.CreateDirectory("parent");
            ntfs.SetSecurity("parent", parent);
            fs.OpenFile(inherited, FileMode.CreateNew, FileAccess.Write).Dispose();
            ntfs.OpenFile(supplied, FileMode.CreateNew, FileAccess.Write, new NewFileOptions(null, null, descriptor)).Dispose();
        }

        using var reopened = NtfsTestVolume.RemountReadOnly(image);
        Assert.Equal(parent.GetSecurityDescriptorBinaryForm(), reopened.GetSecurity("parent").GetSecurityDescriptorBinaryForm());
        Assert.Equal(descriptor.GetSecurityDescriptorBinaryForm(), reopened.GetSecurity(supplied).GetSecurityDescriptorBinaryForm());
        var sd = reopened.GetSecurity(inherited);
        var acl = Assert.IsType<RawAcl>(sd.DiscretionaryAcl);
        Assert.Equal(2, acl.Count);
        Assert.Equal(0x001F01FF, Assert.IsType<CommonAce>(acl[0]).AccessMask);
        Assert.Equal(0x001200A9, Assert.IsType<CommonAce>(acl[1]).AccessMask);
        var audit = Assert.IsType<RawAcl>(sd.SystemAcl);
        Assert.Equal(0x00120116, Assert.IsType<CommonAce>(audit[0]).AccessMask);
    }

    [Fact]
    public void SplitCannotOverflowAclSize()
    {
        var parent = new RawSecurityDescriptor("O:SYG:BAD:(A;OICI;GA;;;SY)");
        var acl = Assert.IsType<RawAcl>(parent.DiscretionaryAcl);
        // 8-byte header plus two 20-byte ACEs per source entry.
        while (acl.Count < 1638)
        {
            acl.InsertAce(acl.Count, acl[0]);
        }

        var child = SecurityDescriptor.CalcNewObjectDescriptor(parent, isContainer: true);
        Assert.Equal(65528, Assert.IsType<RawAcl>(child.DiscretionaryAcl).BinaryLength);
        acl.InsertAce(acl.Count, acl[0]);
        Assert.Throws<IOException>(() => SecurityDescriptor.CalcNewObjectDescriptor(parent, isContainer: true));
    }
}
