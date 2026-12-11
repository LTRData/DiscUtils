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
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Iscsi;
using Xunit;

namespace LibraryTests.Iscsi;

/// <summary>
/// The operational keys of the login (RFC 7143 6.2, section 13) against <see cref="FakeTarget"/>: what DiscUtils
/// answers to a target's proposals, and which answers to its own proposals and declarations it accepts.
/// </summary>
[Collection(nameof(ConnectionUnsolicitedPduTest))]
public sealed class LoginNegotiationTest : IDisposable
{
    private readonly TimeSpan _originalKeepAliveInterval;

    public LoginNegotiationTest()
    {
        _originalKeepAliveInterval = Connection.KeepAliveInterval;
        Connection.KeepAliveInterval = Timeout.InfiniteTimeSpan;
    }

    public void Dispose()
    {
        Connection.KeepAliveInterval = _originalKeepAliveInterval;
    }

    /// <summary>
    /// A key the target proposes is answered with the key's result function applied to DiscUtils' own value, so the
    /// session stays within what DiscUtils implements: no error recovery, data in order, an R2T for all non-immediate
    /// data, one connection, one outstanding R2T and no digests (a list without None is answered Reject, 6.2.1).
    /// DiscUtils used to echo whatever the target proposed, CRC32C included. A smaller FirstBurstLength from the target
    /// is accepted and limits the immediate data.
    /// </summary>
    [Fact]
    public async Task TargetProposalsAreAnsweredWithTheResultFunction()
    {
        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings
        {
            Proposals =
            [
                "ErrorRecoveryLevel=2",
                "DataSequenceInOrder=No",
                "DataPDUInOrder=No",
                "InitialR2T=No",
                "MaxOutstandingR2T=8",
                "MaxConnections=4",
                "FirstBurstLength=16384",
                "HeaderDigest=CRC32C",
                "DataDigest=CRC32C,None",
            ],
        });
        try
        {
            var expected = new Dictionary<string, string>
            {
                ["ErrorRecoveryLevel"] = "0",
                ["DataSequenceInOrder"] = "Yes",
                ["DataPDUInOrder"] = "Yes",
                ["InitialR2T"] = "Yes",
                ["MaxOutstandingR2T"] = "1",
                ["MaxConnections"] = "1",
                ["FirstBurstLength"] = "16384",
                ["HeaderDigest"] = "Reject",
                ["DataDigest"] = "None",
            };
            Assert.Equal(expected, target.InitiatorAnswers);
            Assert.Equal("Normal", target.SecurityKeys["SessionType"]);
            Assert.DoesNotContain("HeaderDigest", target.InitiatorKeys.Keys);
            Assert.DoesNotContain("DataDigest", target.InitiatorKeys.Keys);
            Assert.Equal(Digest.None, session.ActiveConnection.HeaderDigest);
            Assert.Equal(Digest.None, session.ActiveConnection.DataDigest);

            // The immediate data of a 64 KiB write is now 16 KiB (FakeTarget.ReadCommand checks FirstBurstLength).
            var data = ConnectionTransferTest.Pattern(64 * 1024);
            FakeWrite? received = null;
            var server = target.Run(() =>
            {
                var command = target.ReadCommand();
                Assert.Equal(16384, command.ImmediateData.Length);
                received = target.ReceiveWriteData(command, r2tLength: target.MaxBurstLength);
            });

            Assert.Equal(data.Length, await ConnectionTransferTest.Bounded(ConnectionTransferTest.Write(session, useAsync: true, 0, data)));
            await ConnectionTransferTest.Bounded(server);
            Assert.NotNull(received);
            Assert.Equal(data, received.Data);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// An answer the result function cannot produce from DiscUtils' proposal, a value outside the key's range, a value
    /// that is not a value of the key's type, or NotUnderstood for a key of RFC 7143, is a protocol error that fails
    /// the login (6.2, 6.2.2). So is a target declaring a MaxRecvDataSegmentLength below 512, or proposing a value
    /// reserved for answers. DiscUtils used to take any of these as the outcome.
    /// </summary>
    [Theory]
    [InlineData("DefaultTime2Retain", "120", false)]     // Minimum: more than DiscUtils proposed (60)
    [InlineData("DefaultTime2Wait", "3601", false)]      // above the range 0-3600
    [InlineData("DefaultTime2Retain", "NotUnderstood", false)]
    [InlineData("DefaultTime2Retain", "sixty", false)]
    [InlineData("DefaultTime2Retain", "020", false)]      // a decimal-constant has no leading 0 (6.1)
    [InlineData("DefaultTime2Retain", "0x", false)]       // a hex-constant needs digits
    [InlineData("DefaultTime2Retain", "0x1G", false)]
    [InlineData("MaxRecvDataSegmentLength", "100", false)] // the target's declaration, below 512
    [InlineData("MaxRecvDataSegmentLength", "NotUnderstood", false)]
    [InlineData("ErrorRecoveryLevel", "Reject", true)]   // a proposal of a reserved value
    [InlineData("MaxBurstLength", "16777216", false)]    // above the range 512-(2**24-1), and the proposal (8 MiB)
    public void InadmissibleValueFailsTheLogin(string key, string value, bool asProposal)
    {
        using var target = FakeTarget.Start();
        var settings = asProposal
            ? new FakeTargetSettings { Proposals = [$"{key}={value}"] }
            : new FakeTargetSettings
            {
                MaxRecvDataSegmentLength = key == "MaxRecvDataSegmentLength" ? null : 262144,
                AnswerOverrides = new Dictionary<string, string> { [key] = value },
            };

        var error = Assert.Throws<InvalidProtocolException>(() => target.Login(settings));
        Assert.Contains(key, error.Message);
    }

    /// <summary>
    /// DiscUtils proposes MaxBurstLength 8 MiB (13.13, result function Minimum): the target may answer that or any
    /// smaller value in the key's range, which becomes the session's MaxBurstLength; a larger or out-of-range answer
    /// fails the login, and "Reject" leaves the default of 256 KiB.
    /// </summary>
    [Theory]
    [InlineData("8388608", 8 << 20)]
    [InlineData("262144", 256 * 1024)]
    [InlineData("512", 512)]
    [InlineData("0x80000", 512 * 1024)]
    [InlineData("Reject", 256 * 1024)]
    [InlineData("8388609", null)]
    [InlineData("16777215", null)]
    [InlineData("511", null)]
    public void MaxBurstLengthAnswerToThe8MiBProposal(string answer, int? expected)
    {
        using var target = FakeTarget.Start();
        var settings = new FakeTargetSettings { AnswerOverrides = new Dictionary<string, string> { ["MaxBurstLength"] = answer } };
        if (expected is null)
        {
            Assert.Throws<InvalidProtocolException>(() => target.Login(settings));
            return;
        }

        var session = target.Login(settings);
        try
        {
            Assert.Equal("8388608", target.InitiatorKeys["MaxBurstLength"]);
            Assert.Equal(expected, session.MaxBurstLength);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// A numerical-value may be a hex-constant as well as a decimal-constant (6.1), in answers and declarations.
    /// </summary>
    [Fact]
    public void HexConstantsAreNumericalValues()
    {
        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings
        {
            MaxRecvDataSegmentLength = null,
            AnswerOverrides = new Dictionary<string, string> { ["DefaultTime2Retain"] = "0x0f", ["MaxRecvDataSegmentLength"] = "0X1000" },
        });
        try
        {
            Assert.Equal(15, session.DefaultTime2Retain);
            Assert.Equal(4096, session.ActiveConnection.TargetMaxRecvDataSegmentLength);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// Where each operational value comes from after a login in which the target answers what DiscUtils proposes and
    /// proposes nothing itself: explicit outcomes of DiscUtils' proposals, DiscUtils' own declaration, the default for
    /// a declaration the target omitted, and the RFC 7143 default for every key nobody proposed (section 13).
    /// </summary>
    [Fact]
    public void NegotiatedValuesComeFromAnswersDeclarationsOrDefaults()
    {
        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings { MaxRecvDataSegmentLength = null });
        try
        {
            // Explicit outcomes: DiscUtils proposed 0 and 60, the target answered by Maximum and Minimum.
            Assert.Equal("0", target.InitiatorKeys["DefaultTime2Wait"]);
            Assert.Equal(2, session.DefaultTime2Wait);
            Assert.Equal("60", target.InitiatorKeys["DefaultTime2Retain"]);
            Assert.Equal(20, session.DefaultTime2Retain);

            // Declarations: DiscUtils' own, and the default for the one the target omitted.
            Assert.Equal(8 << 20, session.ActiveConnection.InitiatorMaxRecvDataSegmentLength);
            Assert.Equal(8192, session.ActiveConnection.TargetMaxRecvDataSegmentLength);

            // DiscUtils proposes MaxBurstLength 8 MiB; this target answers with its own 256 KiB (Minimum).
            Assert.Equal("8388608", target.InitiatorKeys["MaxBurstLength"]);
            Assert.Equal(262144, session.MaxBurstLength);

            // Defaults of the keys nobody proposed.
            Assert.Equal(65536, session.FirstBurstLength);
            Assert.True(session.ImmediateData);
            Assert.True(session.InitialR2T);
            Assert.Equal(1, session.MaxOutstandingR2T);
            Assert.True(session.DataPDUInOrder);
            Assert.True(session.DataSequenceInOrder);
            Assert.Equal(0, session.ErrorRecoveryLevel);
            Assert.Equal(1, session.MaxConnections);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// A proposal is not a result until the target answers it (6.2), and for these keys an answer is required (6.2.2).
    /// A target that ends the operational stage without answering fails the login, instead of DiscUtils taking its own
    /// proposal as the outcome, which it used to.
    /// </summary>
    [Theory]
    [InlineData("DefaultTime2Wait")]
    [InlineData("DefaultTime2Retain")]
    public void UnansweredProposalFailsTheLogin(string key)
    {
        using var target = FakeTarget.Start();
        var error = Assert.Throws<InvalidProtocolException>(() => target.Login(new FakeTargetSettings { UnansweredKeys = [key] }));
        Assert.Contains($"without answering {key}=", error.Message);
    }

    /// <summary>
    /// An answer may come in a later Login Response than the first, here the one that ends the stage; it settles the
    /// proposal there.
    /// </summary>
    [Theory]
    [InlineData("DefaultTime2Retain", 20)]
    [InlineData("DefaultTime2Wait", 2)]
    [InlineData("MaxBurstLength", 262144)]
    public void AnswerInALaterLoginResponseSettlesTheProposal(string key, int expected)
    {
        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings { AnswersInLaterResponse = [key] });
        try
        {
            Assert.True(target.InitiatorKeys.ContainsKey(key));
            Assert.Equal(expected, key switch
            {
                "DefaultTime2Retain" => session.DefaultTime2Retain,
                "DefaultTime2Wait" => session.DefaultTime2Wait,
                _ => session.MaxBurstLength,
            });
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// A target that proposes a FirstBurstLength above the MaxBurstLength it negotiated gets an answer no larger than
    /// MaxBurstLength: DiscUtils itself never agrees to break 13.14.
    /// </summary>
    [Fact]
    public void FirstBurstLengthIsNeverAgreedAboveMaxBurstLength()
    {
        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings
        {
            MaxBurstLength = 32768,
            LeaveFirstBurstLengthAboveMaxBurstLength = true,
            Proposals = ["FirstBurstLength=65536"],
        });
        try
        {
            Assert.Equal("32768", target.InitiatorAnswers["FirstBurstLength"]);
            Assert.Equal(32768, session.FirstBurstLength);
            Assert.Equal(32768, session.MaxBurstLength);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>
    /// DiscUtils proposes MaxBurstLength 8 MiB. A target that ends the stage without answering has not accepted it:
    /// the login fails (6.2, 6.2.2), and DiscUtils does not go on with 8 MiB bursts, or with the default.
    /// </summary>
    [Fact]
    public void UnansweredMaxBurstLengthProposalFailsTheLogin()
    {
        using var target = FakeTarget.Start();
        var error = Assert.Throws<InvalidProtocolException>(() => target.Login(new FakeTargetSettings { UnansweredKeys = ["MaxBurstLength"] }));
        Assert.Equal("8388608", target.InitiatorKeys["MaxBurstLength"]);
        Assert.Contains("without answering MaxBurstLength=8388608", error.Message);
    }

    /// <summary>
    /// The two cases in which an answer is optional (6.2.2) settle without one: a Boolean AND proposal of No, an OR
    /// proposal of Yes. Every other unanswered proposal is an error, a numerical one included.
    /// </summary>
    [Theory]
    [InlineData(nameof(KeyHolder.AndKey), false, true)]
    [InlineData(nameof(KeyHolder.AndKey), true, false)]
    [InlineData(nameof(KeyHolder.OrKey), true, true)]
    [InlineData(nameof(KeyHolder.OrKey), false, false)]
    [InlineData(nameof(KeyHolder.MinimumKey), 5, false)]
    public void OnlyTheOptionalAnswersMayBeMissing(string property, object proposal, bool settles)
    {
        var holder = new KeyHolder();
        var propertyInfo = typeof(KeyHolder).GetProperty(property);
        Assert.NotNull(propertyInfo);
        propertyInfo.SetValue(holder, proposal);
        var attribute = propertyInfo.GetCustomAttribute<ProtocolKeyAttribute>();
        Assert.NotNull(attribute);

        var unanswered = new List<string> { attribute.Name };
        if (settles)
        {
            Settle();
            Assert.Equal(proposal, propertyInfo.GetValue(holder));
        }
        else
        {
            Assert.Throws<InvalidProtocolException>(Settle);
        }

        Assert.Empty(unanswered);

        void Settle() => ProtocolKeyAttribute.CompleteUnanswered(holder, unanswered);
    }

    /// <summary>
    /// The Login Response that ends the stage (T bit) may not carry keys that need an answer (6.3): such a proposal
    /// there fails the login, rather than DiscUtils sending another Login Request after the stage ended, as it used
    /// to. A declaration needs no answer, and neither does a proposal that decides the outcome by itself (a Boolean AND
    /// of No or OR of Yes, 6.2.2); those are accepted there, and DiscUtils gives no answer to them anywhere.
    /// </summary>
    [Theory]
    [InlineData("MaxOutstandingR2T=1", false)]
    [InlineData("ImmediateData=Yes", false)]
    [InlineData("InitialR2T=No", false)]
    [InlineData("TargetAlias=fake target", true)]
    [InlineData("ImmediateData=No", true)]
    [InlineData("InitialR2T=Yes", true)]
    [InlineData("DataPDUInOrder=Yes", true)]
    [InlineData("DataSequenceInOrder=Yes", true)]
    public void KeysInTheFinalLoginResponse(string key, bool accepted)
    {
        using var target = FakeTarget.Start();
        var settings = new FakeTargetSettings { Proposals = [key], ProposalsInFinalResponse = true };
        if (!accepted)
        {
            var error = Assert.Throws<InvalidProtocolException>(() => target.Login(settings));
            Assert.Contains("RFC 7143 6.3", error.Message);
            return;
        }

        var session = target.Login(settings);
        try
        {
            switch (key)
            {
                case "TargetAlias=fake target":
                    Assert.Equal("fake target", session.TargetAlias);
                    break;

                case "ImmediateData=No":
                    Assert.False(session.ImmediateData);
                    break;

                default:
                    Assert.True(session.InitialR2T && session.DataPDUInOrder && session.DataSequenceInOrder && session.ImmediateData);
                    break;
            }
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }

    /// <summary>Keys with each kind of result function, for <see cref="OnlyTheOptionalAnswersMayBeMissing"/>.</summary>
    public sealed class KeyHolder
    {
        [ProtocolKey("TestAnd", "Yes", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, Result = KeyResultFunction.And)]
        public bool AndKey { get; set; }

        [ProtocolKey("TestOr", "No", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, Result = KeyResultFunction.Or)]
        public bool OrKey { get; set; }

        [ProtocolKey("TestMinimum", "1", KeyUsagePhase.OperationalNegotiation, KeySender.Both, KeyType.Negotiated, Result = KeyResultFunction.Minimum)]
        public int MinimumKey { get; set; }
    }

    /// <summary>
    /// "Reject" or "Irrelevant" in answer to a proposal leaves the key at its default (6.2), and the login goes on.
    /// DiscUtils used to fail to parse them as numbers.
    /// </summary>
    [Theory]
    [InlineData("Reject")]
    [InlineData("Irrelevant")]
    public void RejectedProposalLeavesTheDefault(string answer)
    {
        using var target = FakeTarget.Start();
        var session = target.Login(new FakeTargetSettings
        {
            AnswerOverrides = new Dictionary<string, string> { ["DefaultTime2Retain"] = answer },
        });
        try
        {
            Assert.Equal("60", target.InitiatorKeys["DefaultTime2Retain"]);
            Assert.Equal(20, session.DefaultTime2Retain);
        }
        finally
        {
            target.Disconnect();
            session.Dispose();
        }
    }
}
