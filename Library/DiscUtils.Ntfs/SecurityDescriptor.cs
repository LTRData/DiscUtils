//
// Copyright (c) 2008-2011, Kenneth Bell
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.
//

using System;
using System.IO;
using DiscUtils.Core.WindowsSecurity.AccessControl;
using DiscUtils.Streams;

namespace DiscUtils.Ntfs;

internal sealed class SecurityDescriptor : IByteArraySerializable, IDiagnosticTraceable
{
    public SecurityDescriptor() { }

    public SecurityDescriptor(RawSecurityDescriptor secDesc)
    {
        Descriptor = secDesc;
    }

    public RawSecurityDescriptor Descriptor { get; set; }

    public int Size => Descriptor.BinaryLength;

    public int ReadFrom(ReadOnlySpan<byte> buffer)
    {
        Descriptor = new RawSecurityDescriptor(buffer);
        return Descriptor.BinaryLength;
    }

    public void WriteTo(Span<byte> buffer)
    {
        // Write out the security descriptor manually because on NTFS the DACL is written
        // before the Owner & Group.  Writing the components in the same order means the
        // hashes will match for identical Security Descriptors.
        var controlFlags = Descriptor.ControlFlags;
        buffer[0x00] = 1;
        buffer[0x01] = Descriptor.ResourceManagerControl;
        EndianUtilities.WriteBytesLittleEndian((ushort)controlFlags, buffer[0x02..]);

        // Blank out offsets, will fill later
        for (var i = 0x04; i < 0x14; ++i)
        {
            buffer[i] = 0;
        }

        var pos = 0x14;

        var discAcl = Descriptor.DiscretionaryAcl;
        if ((controlFlags & ControlFlags.DiscretionaryAclPresent) != 0 && discAcl != null)
        {
            EndianUtilities.WriteBytesLittleEndian(pos, buffer[0x10..]);
            discAcl.GetBinaryForm(buffer[pos..]);
            pos += Descriptor.DiscretionaryAcl.BinaryLength;
        }
        else
        {
            buffer.Slice(0x10, sizeof(int)).Clear();
        }

        var sysAcl = Descriptor.SystemAcl;
        if ((controlFlags & ControlFlags.SystemAclPresent) != 0 && sysAcl != null)
        {
            EndianUtilities.WriteBytesLittleEndian(pos, buffer[0x0C..]);
            sysAcl.GetBinaryForm(buffer[pos..]);
            pos += Descriptor.SystemAcl.BinaryLength;
        }
        else
        {
            buffer.Slice(0x0C, sizeof(int)).Clear();
        }

        EndianUtilities.WriteBytesLittleEndian(pos, buffer[0x04..]);
        Descriptor.Owner.GetBinaryForm(buffer[pos..]);
        pos += Descriptor.Owner.BinaryLength;

        EndianUtilities.WriteBytesLittleEndian(pos, buffer[0x08..]);
        Descriptor.Group.GetBinaryForm(buffer[pos..]);
        pos += Descriptor.Group.BinaryLength;

        if (pos != Descriptor.BinaryLength)
        {
            throw new IOException("Failed to write Security Descriptor correctly");
        }
    }

    public void Dump(TextWriter writer, string indent)
    {
        writer.WriteLine($"{indent}Descriptor: {Descriptor.GetSddlForm(AccessControlSections.All)}");
    }

    public uint CalcHash()
    {
        Span<byte> buffer = stackalloc byte[Size];
        WriteTo(buffer);
        uint hash = 0;
        for (var i = 0; i < buffer.Length / 4; ++i)
        {
            hash = unchecked(EndianUtilities.ToUInt32LittleEndian(buffer[(i * 4)..]) + ((hash << 3) | (hash >> 29)));
        }

        return hash;
    }

    internal static RawSecurityDescriptor CalcNewObjectDescriptor(RawSecurityDescriptor parent, bool isContainer)
    {
        var sacl = InheritAcl(parent.SystemAcl, isContainer);
        var dacl = InheritAcl(parent.DiscretionaryAcl, isContainer);

        return new RawSecurityDescriptor(parent.ControlFlags, parent.Owner, parent.Group, sacl, dacl);
    }

    private static RawAcl InheritAcl(RawAcl parentAcl, bool isContainer)
    {
        var inheritTest = isContainer ? AceFlags.ContainerInherit : AceFlags.ObjectInherit;

        RawAcl newAcl = null;
        if (parentAcl != null)
        {
            newAcl = new RawAcl(parentAcl.Revision, parentAcl.Count);
            foreach (var ace in parentAcl)
            {
                // [MS-DTYP] 2.5.3.4.4. A directory can carry an object-only ACE for files
                // further down the tree even though the ACE does not apply to the directory.
                var effective = (ace.AceFlags & inheritTest) != 0;
                var propagate = isContainer && (ace.AceFlags & AceFlags.NoPropagateInherit) == 0
                    && (ace.AceFlags & (AceFlags.ObjectInherit | AceFlags.ContainerInherit)) != 0;
                if (effective || propagate)
                {
                    var newAce = ace.Copy();
                    var newFlags = ace.AceFlags & ~AceFlags.InheritOnly;
                    if (!propagate)
                    {
                        newFlags &= ~AceFlags.InheritanceFlags;
                    }
                    else if (!effective)
                    {
                        newFlags |= AceFlags.InheritOnly;
                    }

                    newFlags |= AceFlags.Inherited;

                    newAce.AceFlags = newFlags;
                    AddInheritedAce(newAcl, newAce, isContainer);
                }
            }

            // Splitting generic ACEs can exceed the 16-bit AclSize field ([MS-DTYP] 2.4.5).
            if (newAcl.BinaryLength > ushort.MaxValue)
            {
                throw new IOException("Inherited ACL exceeds the maximum NTFS ACL size.");
            }
        }

        return newAcl;
    }

    private static void AddInheritedAce(RawAcl acl, GenericAce ace, bool isContainer)
    {
        GenericAce inheritable = null;
        if (ace is KnownAce known && (ace.AceFlags & AceFlags.InheritOnly) == 0)
        {
            var mapped = MapGenericFileRights(known.AccessMask);
            if (isContainer && mapped != known.AccessMask
                && (ace.AceFlags & (AceFlags.ObjectInherit | AceFlags.ContainerInherit)) != 0)
            {
                // Win32 ACE Inheritance Rules: keep the generic mask for later generations.
                inheritable = ace.Copy();
                inheritable.AceFlags |= AceFlags.InheritOnly;
                known.AceFlags &= ~AceFlags.InheritanceFlags;
            }

            known.AccessMask = mapped;
        }

        acl.InsertAce(acl.Count, ace);
        if (inheritable != null)
        {
            acl.InsertAce(acl.Count, inheritable);
        }
    }

    // [MS-DTYP] 2.4.3 and the Win32 generic mapping for files and directories.
    private static int MapGenericFileRights(int mask)
    {
        const int GenericRead = unchecked((int)0x80000000);
        const int GenericWrite = 0x40000000;
        const int GenericExecute = 0x20000000;
        const int GenericAll = 0x10000000;

        var result = mask & ~(GenericRead | GenericWrite | GenericExecute | GenericAll);
        if ((mask & GenericRead) != 0)
        {
            result |= 0x00120089; // FILE_GENERIC_READ
        }

        if ((mask & GenericWrite) != 0)
        {
            result |= 0x00120116; // FILE_GENERIC_WRITE
        }

        if ((mask & GenericExecute) != 0)
        {
            result |= 0x001200A0; // FILE_GENERIC_EXECUTE
        }

        if ((mask & GenericAll) != 0)
        {
            result |= 0x001F01FF; // FILE_ALL_ACCESS
        }

        return result;
    }
}
