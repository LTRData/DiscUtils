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

namespace DiscUtils.Iscsi;

/// <summary>
/// How the outcome of a negotiation follows from the value of each side: the "Result function" of a simple-value
/// negotiation (RFC 7143 6.2.2 and each key in section 13), or a list negotiation (6.2.1).
/// </summary>
internal enum KeyResultFunction
{
    /// <summary>
    /// No result function (a declaration, or a key with the historical handling): the value received is taken as it
    /// is.
    /// </summary>
    None,

    /// <summary>Boolean AND: Yes only if both sides want Yes.</summary>
    And,

    /// <summary>Boolean OR: Yes if either side wants Yes.</summary>
    Or,

    /// <summary>The smaller of the two numerical values.</summary>
    Minimum,

    /// <summary>The larger of the two numerical values.</summary>
    Maximum,

    /// <summary>
    /// A list negotiation (6.2.1): the acceptor picks the first value of the proposer's list that it supports, or
    /// answers Reject if there is none. The values DiscUtils supports are
    /// <see cref="ProtocolKeyAttribute.SupportedValues"/>.
    /// </summary>
    List,
}
