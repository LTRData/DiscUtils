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
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace DiscUtils.Iscsi;

[AttributeUsage(AttributeTargets.Property)]
internal sealed class ProtocolKeyAttribute : Attribute
{
    public ProtocolKeyAttribute(string name, string defaultValue, KeyUsagePhase phase, KeySender sender, KeyType type)
    {
        Name = name;
        DefaultValue = defaultValue;
        Phase = phase;
        Sender = sender;
        Type = type;
    }

    public string DefaultValue { get; }

    public bool LeadingConnectionOnly { get; set; }

    public string Name { get; }

    public KeyUsagePhase Phase { get; }

    public KeySender Sender { get; }

    public KeyType Type { get; }

    public bool UsedForDiscovery { get; set; }

    /// <summary>
    /// For a negotiated key, how the outcome follows from the two sides' values (the key's "Result function" in
    /// RFC 7143 section 13). <see cref="KeyResultFunction.None"/> keeps the historical behavior of taking the
    /// target's value as it is.
    /// </summary>
    public KeyResultFunction Result { get; set; }

    /// <summary>The smallest value RFC 7143 allows for a numerical key; a value the target sends below it is a
    /// protocol error.</summary>
    public int MinimumValue { get; set; } = int.MinValue;

    /// <summary>The largest value RFC 7143 allows for a numerical key; a value the target sends above it is a
    /// protocol error.</summary>
    public int MaximumValue { get; set; } = int.MaxValue;

    /// <summary>For a <see cref="KeyResultFunction.List"/> key, the values DiscUtils implements, comma separated.</summary>
    public string SupportedValues { get; set; }

    private const string NotUnderstoodValue = "NotUnderstood";
    private const string RejectValue = "Reject";
    private const string IrrelevantValue = "Irrelevant";

    /// <summary>
    /// Applies the value the target sent for this key to <paramref name="property"/> of <paramref name="owner"/> and
    /// returns what the initiator answers, or <see langword="null"/> when no answer is due.
    /// <para>
    /// For a key with a <see cref="Result"/> function the rules of RFC 7143 6.2 and 6.2.2 apply. If the initiator
    /// proposed the key, the target's value is the outcome, and must be one the result function can produce from
    /// the initiator's proposal (for example no larger than it for <see cref="KeyResultFunction.Minimum"/>); "Reject"
    /// or "Irrelevant" leave the key at its default. If the target proposed the key, the outcome is the result
    /// function of both values, which is also the answer, except where the proposal alone decides the outcome (a
    /// Boolean AND proposal of No, an OR proposal of Yes), whose answer is optional (6.2.2) and is not given. This keeps
    /// the negotiated session within what the
    /// initiator implements, whatever the target asks for (for example ErrorRecoveryLevel stays 0 and
    /// DataSequenceInOrder stays Yes). Any other value, and NotUnderstood (every RFC 7143 key must be understood), is a
    /// protocol error. A <see cref="KeyResultFunction.List"/> key is answered with the first value of the target's list
    /// that is in <see cref="SupportedValues"/>, or Reject (6.2.1), and the target's answer to a list DiscUtils proposed
    /// must be one value of it.
    /// </para>
    /// <para>
    /// Other keys keep the historical behavior: the value is taken as received (after a range check for numerical
    /// keys that declare one), and a negotiated key the initiator did not propose is answered with that value.
    /// </para>
    /// </summary>
    /// <param name="owner">The object with the key's property.</param>
    /// <param name="property">The property carrying this attribute.</param>
    /// <param name="received">The value the target sent.</param>
    /// <param name="proposedByInitiator">Whether the initiator sent this key first in this negotiation, which makes
    /// the target's value an answer rather than a proposal of its own.</param>
    /// <returns>The value to answer with, or <see langword="null"/>.</returns>
    /// <exception cref="InvalidProtocolException">The target's value is not admissible.</exception>
    internal string Consume(object owner, PropertyInfo property, string received, bool proposedByInitiator)
    {
        var valueType = property.PropertyType;

        if (Result == KeyResultFunction.None)
        {
            // A numerical key must carry a number in its range: "NotUnderstood" used to become 0 here.
            var value = valueType == typeof(int) || valueType == typeof(int?)
                ? ParseValue(received, typeof(int))
                : GetValueAsObject(received, valueType);

            property.SetValue(owner, value);

            return Type == KeyType.Negotiated && !proposedByInitiator
                ? GetValueAsString(property.GetValue(owner), valueType)
                : null;
        }

        if (received is RejectValue or IrrelevantValue)
        {
            if (!proposedByInitiator)
            {
                throw new InvalidProtocolException($"Target proposed {Name}={received}, a reserved value that may only be an answer (RFC 7143 6.2)");
            }

            // The key keeps the value it had before this negotiation: its default (6.2).
            property.SetValue(owner, GetValueAsObject(DefaultValue, valueType));
            return null;
        }

        if (received == NotUnderstoodValue)
        {
            throw new InvalidProtocolException($"Target answered {Name}=NotUnderstood, but every iSCSI implementation must understand this key (RFC 7143 6.2)");
        }

        if (Result == KeyResultFunction.List)
        {
            return ConsumeList(owner, property, received, proposedByInitiator);
        }

        var theirs = ParseValue(received, valueType);
        var ours = property.GetValue(owner);
        var outcome = Combine(ours, theirs);

        if (proposedByInitiator)
        {
            if (!outcome.Equals(theirs))
            {
                throw new InvalidProtocolException($"Target answered {Name}={received} to the proposal {GetValueAsString(ours, valueType)}, which the result function ({Result}) does not allow (RFC 7143 6.2.2)");
            }

            property.SetValue(owner, theirs);
            return null;
        }

        property.SetValue(owner, outcome);

        // When the target's proposal alone decides the outcome (AND with No, OR with Yes), the answer is optional
        // (6.2.2). Giving none lets a target propose such a key in the Login Response that ends the stage (6.3).
        if (IsDecidedByProposal(theirs))
        {
            return null;
        }

        return GetValueAsString(outcome, valueType);
    }

    /// <summary>
    /// Whether a proposal of <paramref name="value"/> decides the outcome by itself, which makes an answer optional
    /// (RFC 7143 6.2.2): No for a Boolean AND, Yes for a Boolean OR.
    /// </summary>
    private bool IsDecidedByProposal(object value) =>
        (Result == KeyResultFunction.And && value is false) || (Result == KeyResultFunction.Or && value is true);

    /// <summary>
    /// Settles the keys of <paramref name="owner"/> that the initiator proposed and the target did not answer by the end
    /// of the login stage, and forgets them.
    /// <para>
    /// A negotiation is complete when the acceptor has answered (RFC 7143 6.2), and the result may only come from values
    /// actually exchanged. For a simple-value negotiation the acceptor must answer (6.2.2), except for a Boolean AND
    /// proposal of No or an OR proposal of Yes, whose outcome the proposal already decides; a list proposal must be
    /// answered too (6.2.1). So those two Boolean cases keep the proposal, and any other unanswered proposal is a
    /// protocol error that fails the login: the proposal is never taken as accepted, nor silently replaced by the
    /// default. Declarations (such as MaxRecvDataSegmentLength) expect no answer and are not tracked.
    /// </para>
    /// </summary>
    /// <typeparam name="T">
    /// The type whose properties carry the keys. Taking the properties from a type parameter, rather than from
    /// <c>owner.GetType()</c>, lets trimming and Native AOT keep exactly those properties (IL2075 otherwise).
    /// </typeparam>
    /// <param name="owner">The session or connection that proposed the keys.</param>
    /// <param name="unanswered">The names of its proposals still unanswered; cleared.</param>
    /// <exception cref="InvalidProtocolException">A proposal that needed an answer was not answered.</exception>
    internal static void CompleteUnanswered<
#if NET5_0_OR_GREATER
        [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.NonPublicProperties)]
#endif
        T>(T owner, ICollection<string> unanswered)
        where T : notnull
    {
        try
        {
            foreach (var property in typeof(T).GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var attr = property.GetCustomAttribute<ProtocolKeyAttribute>();
                if (attr != null && attr.Type == KeyType.Negotiated && unanswered.Contains(attr.Name))
                {
                    attr.SettleUnanswered(owner, property);
                }
            }
        }
        finally
        {
            unanswered.Clear();
        }
    }

    /// <summary>
    /// Settles this key, which the initiator proposed and the target did not answer (see
    /// <see cref="CompleteUnanswered{T}(T, ICollection{string})"/>).
    /// </summary>
    /// <param name="owner">The object with the key's property, which holds the proposal.</param>
    /// <param name="property">The property carrying this attribute.</param>
    /// <exception cref="InvalidProtocolException">The proposal needed an answer.</exception>
    internal void SettleUnanswered(object owner, PropertyInfo property)
    {
        var proposal = property.GetValue(owner);
        if (IsDecidedByProposal(proposal))
        {
            return;
        }

        throw new InvalidProtocolException($"Target ended the login stage without answering {Name}={GetValueAsString(proposal, property.PropertyType)}, which DiscUtils proposed: a proposal is not a result until it is answered (RFC 7143 6.2, 6.2.2)");
    }

    private string ConsumeList(object owner, PropertyInfo property, string received, bool proposedByInitiator)
    {
        var supported = SupportedValues.Split(',');

        if (proposedByInitiator)
        {
            // The answer selects one value of the initiator's list; anything else is a protocol error (6.2.1). The
            // initiator only ever proposes values it supports.
            if (Array.IndexOf(supported, received) < 0)
            {
                throw new InvalidProtocolException($"Target answered {Name}={received}, which is not a value DiscUtils proposed (RFC 7143 6.2.1)");
            }

            property.SetValue(owner, GetValueAsObject(received, property.PropertyType));
            return null;
        }

        var choice = received.Split(',').FirstOrDefault(value => Array.IndexOf(supported, value) >= 0);
        if (choice is null)
        {
            // None of the target's values is implemented: the key keeps its default (6.2, 6.2.1).
            property.SetValue(owner, GetValueAsObject(DefaultValue, property.PropertyType));
            return RejectValue;
        }

        property.SetValue(owner, GetValueAsObject(choice, property.PropertyType));
        return choice;
    }

    private object ParseValue(string received, Type valueType)
    {
        if (valueType == typeof(bool))
        {
            return received switch
            {
                "Yes" => true,
                "No" => false,
                _ => throw new InvalidProtocolException($"Target sent {Name}={received}, which is not a boolean-value (RFC 7143 6.1)"),
            };
        }

        if (valueType == typeof(int))
        {
            if (!TryParseNumericalValue(received, out var number))
            {
                throw new InvalidProtocolException($"Target sent {Name}={received}, which is not a numerical-value (RFC 7143 6.1)");
            }

            if (number > int.MaxValue || (int)number < MinimumValue || (int)number > MaximumValue)
            {
                throw new InvalidProtocolException($"Target sent {Name}={received}, outside the range {MinimumValue} to {MaximumValue} (RFC 7143 section 13)");
            }

            return (int)number;
        }

        throw new NotSupportedException($"Result function {Result} on a key of type {valueType}");
    }

    /// <summary>
    /// Parses a numerical-value (RFC 7143 6.1): a decimal-constant ("0", or digits not starting with 0) or a
    /// hex-constant ("0x" or "0X" and hexadecimal digits), less than 2^64.
    /// </summary>
    internal static bool TryParseNumericalValue(string text, out ulong value)
    {
        value = 0;
        if (text.Length > 2 && text[0] == '0' && (text[1] == 'x' || text[1] == 'X'))
        {
            var digits = text.AsSpan(2).TrimStart('0');
            if (digits.Length > 16)
            {
                return false;
            }

            foreach (var c in text.AsSpan(2))
            {
                if (!Uri.IsHexDigit(c))
                {
                    return false;
                }
            }

            foreach (var c in digits)
            {
                value = (value << 4) | (uint)(c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10);
            }

            return true;
        }

        if (text.Length == 0 || text.Length > 20 || (text[0] == '0' && text.Length > 1))
        {
            return false;
        }

        foreach (var c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private object Combine(object ours, object theirs) => Result switch
    {
        KeyResultFunction.And => (bool)ours && (bool)theirs,
        KeyResultFunction.Or => (bool)ours || (bool)theirs,
        KeyResultFunction.Minimum => Math.Min((int)ours, (int)theirs),
        KeyResultFunction.Maximum => Math.Max((int)ours, (int)theirs),
        _ => throw new NotSupportedException($"Result function {Result}"),
    };

    internal static string GetValueAsString(object value, Type valueType)
    {
        if (value == null)
        {
            return "NotUnderstood";
        }

        if (valueType == typeof(bool) || valueType == typeof(bool?))
        {
            return (bool)value ? "Yes" : "No";
        }

        if (valueType == typeof(string))
        {
            return (string)value;
        }

        if (valueType == typeof(int) || valueType == typeof(int?))
        {
            return ((int)value).ToString(CultureInfo.InvariantCulture);
        }

        if (valueType.IsEnum
            || (valueType.IsGenericType && valueType.GetGenericTypeDefinition() == typeof(Nullable<>) && valueType.GetGenericArguments()[0].IsEnum))
        {
            var infos = valueType.IsEnum ? valueType.GetFields()
                : valueType.GetGenericArguments()[0].GetFields();

            foreach (var info in infos)
            {
                if (info.IsLiteral)
                {
                    var literalValue = info.GetValue(null);
                    if (literalValue.Equals(value))
                    {
                        var attr = info.GetCustomAttribute<ProtocolKeyValueAttribute>();
                        return attr.Name;
                    }
                }
            }

            throw new NotImplementedException();
        }

        throw new NotSupportedException($"Unknown property type: {valueType}");
    }

    internal static object GetValueAsObject(string value, Type valueType)
    {
        if (value == "NotUnderstood")
        {
            return null;
        }

        if (valueType == typeof(bool) || valueType == typeof(bool?))
        {
            return value == "Yes";
        }

        if (valueType == typeof(string))
        {
            return value;
        }

        if (valueType == typeof(int) || valueType == typeof(int?))
        {
            return int.Parse(value, CultureInfo.InvariantCulture);
        }

        if (valueType.IsEnum
            || (valueType.IsGenericType && valueType.GetGenericTypeDefinition() == typeof(Nullable<>) && valueType.GetGenericArguments()[0].IsEnum))
        {
            // Handle comma-separated values (e.g., "CRC32C,None")
            var valuesToTry = value.Split(',');

            var infos = valueType.IsEnum ? valueType.GetFields()
                : valueType.GetGenericArguments()[0].GetFields();

            // Special case for Digest: prefer "None" if available to avoid CRC32C complexity
            if (valueType.Name == "Digest" && valuesToTry.Any(v => v.Trim().Equals("None", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var info in infos)
                {
                    if (info.IsLiteral)
                    {
                        var attr = info.GetCustomAttribute<ProtocolKeyValueAttribute>();
                        if (attr != null && attr.Name.Equals("None", StringComparison.OrdinalIgnoreCase))
                        {
                            return info.GetValue(null);
                        }
                    }
                }
            }

            // Try each value in the comma-separated list
            foreach (var valueToTry in valuesToTry)
            {
                var trimmedValue = valueToTry.Trim();
                foreach (var info in infos)
                {
                    if (info.IsLiteral)
                    {
                        var attr = info.GetCustomAttribute<ProtocolKeyValueAttribute>();
                        if (attr != null && attr.Name == trimmedValue)
                        {
                            return info.GetValue(null);
                        }
                    }
                }
            }

            throw new NotImplementedException($"Could not find enum value '{value}' in type {valueType.Name}");
        }

        throw new NotSupportedException($"Unknown property type: {valueType}");
    }

    internal bool ShouldTransmit(object currentValue, Type valueType, KeyUsagePhase phase, bool discoverySession)
    {
        return
            (Phase & phase) != 0
            && (!discoverySession || UsedForDiscovery)
            && currentValue != null
            && GetValueAsString(currentValue, valueType) != DefaultValue
            && (Sender & KeySender.Initiator) != 0;
    }
}