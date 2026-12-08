# diagnostic-privacy Specification

## Purpose
Redaction of window titles, profile paths, and credential-like values in logs, doctor output, and support bundles.
## Requirements
### Requirement: Support-bundle text SHALL not contain personal paths or secrets
Every support-bundle entry, including doctor text, JSON, trace, and recent-log text, SHALL sanitize embedded profile/AppData paths case-insensitively across slash styles and SHALL redact usernames, `Environment.MachineName`, standalone `Environment.UserDomainName`, bare HTTP/HTTPS URLs (`<url>`), absolute executable/error paths (without swallowing unrelated trailing diagnostic tokens on the same line), and credential/token-like values before writing the ZIP. `IconService` error logs SHALL redact `exePath`, bound its icon cache with LRU eviction and a negative-cache TTL, and `GroupViewModel.ProjectIcon` SHALL NOT retain an unbounded `Task.WhenAll` chain.

#### Scenario: Embedded path variants are removed from every representation
- **WHEN** a diagnostic contains quoted, unquoted, JSON, timestamp-prefixed, mixed-case, or slash-variant user/AppData paths
- **THEN** no bundle entry contains the actual username, profile path, AppData path, or equivalent personal path

#### Scenario: A generated archive is inspected entry by entry
- **WHEN** a real support ZIP is generated on the current machine
- **THEN** every entry passes the privacy fixture scan (including machine-name absence) and the archive remains readable

#### Scenario: Machine name, domain name, and bare URL are redacted
- **WHEN** diagnostic text contains `Environment.MachineName`, `Environment.UserDomainName`, or `https://intranet.corp/secret-doc`
- **THEN** `SanitizeText` replaces them with redacted placeholders while preserving adjacent diagnostic key-value fields

#### Scenario: Embedded path redaction preserves trailing error metadata
- **WHEN** a log line contains `Failed C:\foo\bar.json reason=locked code=32`
- **THEN** `SanitizeText` redacts the path while preserving `reason=locked code=32`

