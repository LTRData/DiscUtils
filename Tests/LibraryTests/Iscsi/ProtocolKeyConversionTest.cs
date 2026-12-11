//
// Copyright (c) 2026, DiscUtils contributors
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
using System.Collections.Generic;
using System.Reflection;
using DiscUtils.Iscsi;
using Xunit;

namespace LibraryTests.Iscsi;

public sealed class ProtocolKeyConversionTest
{
    // New enum key types must be visible to the trimmer as well as carrying the wire attributes.
    [Theory]
    [InlineData(typeof(Session))]
    [InlineData(typeof(Connection))]
    public void EveryDeclaredEnumKeyUsesItsFieldMappings(Type owner)
    {
        foreach (var property in owner.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            if (!type.IsEnum || !property.IsDefined(typeof(ProtocolKeyAttribute), false))
            {
                continue;
            }

            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                var mapping = field.GetCustomAttribute<ProtocolKeyValueAttribute>();
                Assert.NotNull(mapping);
                var value = field.GetValue(null);
                Assert.Equal(mapping.Name, ProtocolKeyAttribute.GetValueAsString(value, property.PropertyType));
                Assert.Equal(value, ProtocolKeyAttribute.GetValueAsObject(mapping.Name, property.PropertyType));
            }
        }
    }

    // Wire spellings from RFC 7143 sections 13.1 and 13.21, independent of the enum member names.
    [Theory]
    [InlineData(typeof(Digest), Digest.None, "None")]
    [InlineData(typeof(Digest), Digest.Crc32c, "CRC32C")]
    [InlineData(typeof(Digest?), Digest.None, "None")]
    [InlineData(typeof(Digest?), Digest.Crc32c, "CRC32C")]
    [InlineData(typeof(SessionType), SessionType.Normal, "Normal")]
    [InlineData(typeof(SessionType), SessionType.Discovery, "Discovery")]
    [InlineData(typeof(SessionType?), SessionType.Normal, "Normal")]
    [InlineData(typeof(SessionType?), SessionType.Discovery, "Discovery")]
    [InlineData(typeof(bool?), false, "No")]
    [InlineData(typeof(bool), true, "Yes")]
    [InlineData(typeof(int?), 8192, "8192")]
    [InlineData(typeof(int), 0, "0")]
    [InlineData(typeof(string), "target", "target")]
    public void ConvertsDeclaredTypeInBothDirections(Type type, object value, string text)
    {
        Assert.Equal(text, ProtocolKeyAttribute.GetValueAsString(value, type));
        Assert.Equal(value, ProtocolKeyAttribute.GetValueAsObject(text, type));
        Assert.Equal("NotUnderstood", ProtocolKeyAttribute.GetValueAsString(null, type));
        Assert.Null(ProtocolKeyAttribute.GetValueAsObject("NotUnderstood", type));
    }

    [Theory]
    [InlineData(typeof(SessionType), "unknown, Normal ,Discovery", SessionType.Normal)]
    [InlineData(typeof(SessionType?), " , Discovery, Normal", SessionType.Discovery)]
    [InlineData(typeof(Digest), "CRC32C, None", Digest.None)]
    [InlineData(typeof(Digest), "CRC32C, nOnE ", Digest.None)]
    [InlineData(typeof(Digest), "unknown, CRC32C ", Digest.Crc32c)]
    [InlineData(typeof(Digest?), "CRC32C,None", Digest.Crc32c)]
    [InlineData(typeof(Digest?), " none,CRC32C", Digest.Crc32c)]
    public void OnlyNonNullableDigestPrefersNoneOverAnEarlierMatch(Type type, string text, object expected)
        => Assert.Equal(expected, ProtocolKeyAttribute.GetValueAsObject(text, type));

    [Theory]
    [InlineData(typeof(Digest), "Crc32c")]
    [InlineData(typeof(Digest?), "none")]
    [InlineData(typeof(SessionType), "normal,0")]
    [InlineData(typeof(SessionType?), " , ")]
    public void UnrecognizedEnumValuesRetainTheOriginalInputAndTypeInTheError(Type type, string text)
    {
        var error = Assert.Throws<NotImplementedException>(() => ProtocolKeyAttribute.GetValueAsObject(text, type));
        Assert.Equal($"Could not find enum value '{text}' in type {type.Name}", error.Message);
    }

    [Fact]
    public void InvalidValuesAndUnsupportedTypesKeepDistinctFailures()
    {
        Assert.Throws<NotImplementedException>(() => ProtocolKeyAttribute.GetValueAsString((Digest)99, typeof(Digest?)));
        Assert.Throws<NotImplementedException>(() => ProtocolKeyAttribute.GetValueAsString(SessionType.Normal, typeof(Digest)));
        Assert.Throws<NotSupportedException>(() => ProtocolKeyAttribute.GetValueAsString(1L, typeof(long)));
        Assert.Throws<NotSupportedException>(() => ProtocolKeyAttribute.GetValueAsObject("1", typeof(long?)));
    }

    [Fact]
    public void NullableListNegotiationValidatesAnswersBeforeChangingTheProperty()
    {
        var holder = new KeyHolder();
        var property = typeof(KeyHolder).GetProperty(nameof(KeyHolder.Value));
        Assert.NotNull(property);
        var key = property.GetCustomAttribute<ProtocolKeyAttribute>();
        Assert.NotNull(key);

        Assert.False(key.ShouldTransmit(holder.Value, property.PropertyType, KeyUsagePhase.OperationalNegotiation, false));
        Assert.Equal("CRC32C", key.Consume(holder, property, "unknown,CRC32C,None", proposedByInitiator: false));
        Assert.Equal(Digest.Crc32c, holder.Value);
        Assert.True(key.ShouldTransmit(holder.Value, property.PropertyType, KeyUsagePhase.OperationalNegotiation, false));

        foreach (var answer in new[] { "None,CRC32C", "none", "NotUnderstood" })
        {
            Assert.Throws<InvalidProtocolException>(() => key.Consume(holder, property, answer, proposedByInitiator: true));
            Assert.Equal(Digest.Crc32c, holder.Value);
        }

        var unanswered = new List<string> { key.Name };
        var error = Assert.Throws<InvalidProtocolException>(() => ProtocolKeyAttribute.CompleteUnanswered(holder, unanswered));
        Assert.Contains("TestDigest=CRC32C", error.Message);
        Assert.Empty(unanswered);

        foreach (var answer in new[] { "None", "Reject", "Irrelevant" })
        {
            holder.Value = Digest.Crc32c;
            Assert.Null(key.Consume(holder, property, answer, proposedByInitiator: true));
            Assert.Equal(Digest.None, holder.Value);
            Assert.False(key.ShouldTransmit(holder.Value, property.PropertyType, KeyUsagePhase.OperationalNegotiation, false));
        }

        holder.Value = Digest.Crc32c;
        Assert.Equal("Reject", key.Consume(holder, property, "unknown", proposedByInitiator: false));
        Assert.Equal(Digest.None, holder.Value);
    }

    // A synthetic two-choice key exercises list order. Real connections support only None.
    private sealed class KeyHolder
    {
        [ProtocolKey("TestDigest", "None", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated,
            Result = KeyResultFunction.List, SupportedValues = "None,CRC32C")]
        public Digest? Value { get; set; }
    }
}
