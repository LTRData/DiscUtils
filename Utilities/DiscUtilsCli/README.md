# DiscUtilsCli (experimental)

DiscUtilsCli was developed to demonstrate and exercise the ReFS and Windows Data Deduplication readers. It also explores whether a unified CLI could eventually replace some of the existing DiscUtils tools. The existing utilities remain supported, with no deprecation in this contribution.

DiscUtilsCli is not intended for production use. Its commands, supported operations, output, implementation and platform requirements may change without notice. The library packages have their own support and qualification status. Further CLI development and platform qualification are separate work.

## Host extraction

The utility reads the source image and publishes each completed file to a host directory. Normal extraction requires an unused output name. Force permits replacing an existing final entry. A failed read or cancellation before publication leaves the previous file intact. Earlier completed files and newly created directories may remain. Extracted files receive their source timestamps where supported. Directories and Linux file creation times use host defaults.

| Host | Current extraction requirements |
| --- | --- |
| Windows | Local drive paths. The implementation opens components relative to directory handles and checks reparse points. UNC destinations are unsupported. |
| Linux x64 and Arm64 | Landlock ABI 3 or later, `openat2`, `/proc/self/fd` and a destination filesystem supporting `O_TMPFILE`. New files and directories use owner-only permissions. |
| macOS, Mono and other unsupported hosts | Extraction is refused. |

The local extraction qualification exercised Linux x64. Further native Windows and Linux Arm64 coverage and adversarial namespace-race testing are deferred. The project targets .NET Framework 4.8, .NET 10 and .NET 11.

The shared Windows device helper also serves DiskClone. Code that referenced the former `DiskClone.UnbufferedNativeStream` executable type requires a source change. Published-library API compatibility covers the library packages.
