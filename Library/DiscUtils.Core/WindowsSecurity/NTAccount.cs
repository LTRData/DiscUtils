using System;
using LTRData.Extensions.Compatibility;

namespace DiscUtils.Core.WindowsSecurity;

public sealed class NTAccount : IdentityReference
{
    public override string Value { get; }

    /// <summary>Creates an account identity from its name.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or consists entirely of whitespace.</exception>
    public NTAccount(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        Value = name;
    }

    /// <summary>Creates an account identity from a domain and an account name.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="accountName"/> is null.</exception>
    /// <exception cref="ArgumentException">The account name is empty or consists entirely of whitespace.</exception>
    public NTAccount(string domainName, string accountName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountName);

        if (domainName == null)
        {
            Value = accountName;
        }
        else
        {
            Value = $@"{domainName}\{accountName}";
        }
    }

    public override bool Equals(object? o) => o is NTAccount nt && nt.Value == Value;

    public override int GetHashCode() => Value.GetHashCode();

    public override bool IsValidTargetType(Type targetType)
    {
        if (targetType == typeof(NTAccount))
        {
            return true;
        }

        if (targetType == typeof(SecurityIdentifier))
        {
            return true;
        }

        return false;
    }

    public override string ToString()
    {
        return Value;
    }

    public override IdentityReference Translate(Type targetType)
    {
        if (targetType == typeof(NTAccount))
        {
            return this; // ? copy
        }

        if (targetType == typeof(SecurityIdentifier))
        {
            var acct = WellKnownAccount.LookupByName(Value);
            if (acct?.Sid is null)
            {
                throw new Exception($"Cannot map account name: {Value}");
            }

            return acct.Sid;
        }

        throw new ArgumentException("Unknown type", nameof(targetType));
    }

    public static bool operator ==(NTAccount left, NTAccount right)
    {
        if (((object)left) == null)
        {
            return (((object)right) == null);
        }

        if (((object)right) == null)
        {
            return false;
        }

        return (left.Value == right.Value);
    }

    public static bool operator !=(NTAccount left, NTAccount right)
    {
        if (((object)left) == null)
        {
            return (((object)right) != null);
        }

        if (((object)right) == null)
        {
            return true;
        }

        return (left.Value != right.Value);
    }
}