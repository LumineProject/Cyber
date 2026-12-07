# Changelog

## 0.1.0 — first public SDK

- Cyber compiler, Cyber.Build, CPM, Lumine runtime and stdlib released as 0.1.0.
- Public formats start at v1: CYLIB, IRBC, CYPKG, CPM lock, LUMN, embedding ABI and backend protocol. Existing development artifacts must be rebuilt from source; the current payload features are retained.
- Verified CYLIB/IRBC packaging, SemVer dependency graph with offline restore, local/HTTPS/Git sources and static registry.
- Includes all previously tested lowering, alias resolution, overload resolution, stdlib cast, UTF-8 and serialization corrections.
- GitHub-native Markdown reference, shared Python build pipeline, Windows/Linux release matrix (automated macOS builds temporarily disabled; local macOS builds retained) and tab-based source style.

- Tag pushes automatically build and publish a verified SDK release through a draft, without creating additional Git branches.

The pre-public baseline passed the full user-run test gate. Re-run the gate on the reset v1 formats and each release host.
