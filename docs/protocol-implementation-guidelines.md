# Protocol and transport implementation guidelines

These requirements apply to new and existing protocol implementations and transport changes in DiscUtils (including iSCSI, NFS, DNS and related networking code). Apply them proportionately to the supported feature set and task scope. Read [AGENTS.md](../AGENTS.md), the shared sections of [IMPLEMENTATION_GUIDELINES.md](../IMPLEMENTATION_GUIDELINES.md), [ARCHITECTURE.md](../ARCHITECTURE.md) and [BUILD.md](../BUILD.md). A small, explicitly scoped and correct implementation is preferable to a feature-complete-looking implementation that silently accepts unsupported behavior.

## 1. Specifications, scope and protocol layers

Identify the normative specification(s), revision, relevant sections and errata. Determine which transport, version, mode and optional features apply. Separate mandatory behavior from supported optional capabilities, unsupported features and deliberate compatibility policies. Do not advertise capabilities without implementing them, or copy assumptions from one peer.

Keep transport framing, directional receive/transmit limits, connection/session negotiation, transaction or command state and the application/storage contract distinct. Document units, ranges, ownership and lifetime of every relevant limit and counter.

For example, ordinary TCP iSCSI ([RFC 7143](https://www.rfc-editor.org/rfc/rfc7143.html), sections 11 and 13) has independent per-receiver PDU payload declarations, session burst limits and SCSI command transfer lengths. A LUN's SCSI Block Limits VPD page is a device capability, not a TCP framing parameter. A missing command limit does not imply that one PDU is the maximum command size. iSER-specific keys ([RFC 7145](https://www.rfc-editor.org/rfc/rfc7145.html)) have different applicability and must not silently replace TCP iSCSI requirements. Document any necessary compatibility behavior with nonconforming peers separately.

## 2. State machines, framing and negotiation

- Define legal states and transitions, including initialization, repeated sequences, completion, alternative legal responses, unsolicited messages and failure. Identify which fields advance or reset at message, sequence, command, connection or session boundaries. Avoid assuming that a flag ending one unit of work completes an entire operation.
- Correlate responses with the outstanding operation, request identifier and applicable sequence information. Verify ordering, offsets, lengths, negotiated bounds and reserved or invalid values before use. A serialized implementation still needs to reject responses belonging to a different request.
- Handle short transport reads and framing boundaries correctly; validate header and payload lengths, padding and integrity checks where applicable. Bound allocations, parsing and outstanding work. Do not assume one transport read yields one complete message.
- Treat peer-supplied values as untrusted. Distinguish local declarations, remote declarations, proposals and effective negotiated results. Enforce applicable default values, valid ranges, negotiation result functions, dependencies and implementation support. Missing, rejected, unknown and invalid parameters are not interchangeable.
- Ensure loops have a provable progress condition, including zero/invalid lengths and truncated data. Validate ranges before allocating, slicing, sending or advancing state. Reject or safely contain invalid input instead of hanging or silently returning successful partial data.

## 3. Completion, failure, cancellation and retry

Distinguish transport success from protocol completion and application success. Check required status and residual/partial counts; do not infer completion solely from a full buffer, a sequence-ending flag or a successful write to the socket. Account for legal responses arriving before expected data is transferred. Handle unsolicited traffic according to the supported protocol model.

Classify unsupported functionality, peer-reported command failure, malformed protocol input, timeout, disconnection and caller cancellation distinctly. Document when a connection remains synchronized and usable, and when a fault requires closing or invalidating it. Preserve the underlying failure and release owned resources; never continue interpreting a potentially desynchronized message stream as if it were intact.

Define retry semantics from the applicable protocol and operation contract, not simply from exception type. A failed or cancelled write may already have reached the peer; do not retry an operation with unknown completion unless the protocol and operation permit it. Document partial progress, visibility and durability guarantees. Use bounded deadlines/cancellation appropriate to the existing API; distinguish local cancellation before any request from cancellation after protocol state has advanced. Do not imply that a cancelled local wait cancels a remote operation.

## 4. Equivalent execution paths

Inspect synchronous and asynchronous code, array/span/memory overloads, framework conditionals, facades, wrappers and alternate implementations affected by the change. Compare the actual state machine, counter initialization/reset, offsets, lengths, completion handling, retry, cleanup, fault containment and returned results. Prefer shared deterministic helpers and state-transition logic without introducing artificial synchronous/asynchronous I/O adapters or unrelated refactoring. See [shared async requirements](../IMPLEMENTATION_GUIDELINES.md#53-async-concurrency-and-flushing-required-where-applicable).

For example, iSCSI Data-Out sequence numbering must restart for each applicable R2T sequence, while Data-In numbering follows the command's input transfer rules (RFC 7143 sections 11.7–11.8). If the counter is initialized inside the R2T loop in one method and outside it in its counterpart, a single-R2T test may pass on both while repeated R2Ts fail. Compare the scopes explicitly and exercise both paths with multiple sequences.

## 5. Deterministic protocol tests

Use a reusable in-process peer or scripted transport where practical to control exact messages, ordering, timing and failures. Reuse existing infrastructure (for example the iSCSI test peer in [Tests/LibraryTests/Iscsi](../Tests/LibraryTests/Iscsi)) rather than inventing a separate peer for each scenario. Keep test expectations independent of the production encoder/decoder and derive wire expectations from the standard or independent reference. The peer must model the relevant negotiation and legal message constraints, except when deliberately testing invalid input. Document deliberate simplifications.

Use parameterized scenarios to cover the applicable dimensions:

| Dimension | Examples |
| --- | --- |
| Framing | Short reads, multiple messages, exact and invalid lengths, padding and truncation. |
| Negotiation | Omitted key/default, explicit smaller/larger supported value, directional asymmetry, unsupported or invalid value, incompatible combination. |
| Sequence and transaction | One/multiple messages per sequence, one/multiple sequences per command, repeated commands, boundary resets, offset/identifier mismatch. |
| Legal completion | Status in the last data message or separate response where permitted, early command failure, short/residual transfer and no-data completion. |
| Unsolicited traffic | Valid interleaved notifications, unsupported messages, unexpected response while idle or busy. |
| Faults | Invalid length/offset, zero progress, truncation, timeout, disconnect, cancellation before and during I/O, safe retry or explicit connection fault. |
| Execution paths | Equivalent sync/async scenarios; relevant runtime and transport variants. |

Select representative combinations, not necessarily every permutation. For a transfer with nested sequences, independently vary outer and inner counts (one and multiple each). For iSCSI, test asymmetric PDU declarations and omitted receive declarations, distinct burst and command limits, multiple R2Ts with per-sequence DataSN reset, alternative legal completion and early SCSI error status. Validate each R2T's permitted range and negotiated burst limit in the peer; test violations separately. Check the subsequent command after a recoverable failure, or assert that an indeterminate connection is unusable.

Assert exact data and metadata, flags, identifiers, lengths, offsets, sequence values, status and subsequent usability. Use bounded waits only as hang guards, not as the primary synchronization mechanism. Ensure failures release the peer/transport and test tasks. Demonstrate that focused regressions fail on the faulty revision where practical. See [general test dimensions](../IMPLEMENTATION_GUIDELINES.md#82-test-dimensions-and-state-transitions).

## 6. Interoperability and review evidence

Complement deterministic tests with independent implementations and representative real peers where feasible. Record versions, configuration, negotiated values, operations, observed results and known limitations. Test data integrity and status, not merely successful connection or throughput. For performance claims, report transfer sizes, relevant limits, network conditions, request counts and comparable baselines. Do not treat successful interoperability with one peer as proof of conformance.

After implementing, review the finished diff against the normative requirements separately from the original implementation reasoning. Check assumptions, supported capability claims, counterpart paths, legal alternate responses, repeated state transitions, and whether the tests would detect a violation. For substantial changes, provide a compact requirement-to-code-to-test mapping in the PR or verification report.

Example (illustrative, not a statement of current implementation coverage):

| Requirement | Reference | Implementation area | Evidence to obtain |
| --- | --- | --- | --- |
| Data sequence ending and command completion are distinct | RFC 7143 §11.7 | iSCSI command receive loop | Multiple sequences; separate status and sense response |
| Data-Out numbering follows its sequence | RFC 7143 §§11.7–11.8 | iSCSI R2T processing | Multiple R2Ts, both sync and async |
| MaxRecvDataSegmentLength is directional with a defined default | RFC 7143 §13.12 | iSCSI login and outgoing segmentation | Asymmetric and omitted declarations |

Report actual test execution, independent references, intentional deviations, unresolved findings and unsupported or unverified features. Follow [CONTRIBUTING.md](../CONTRIBUTING.md) for PR reporting and [BUILD.md](../BUILD.md) for platform verification.
