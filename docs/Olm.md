# Outlook for Mac OLM reader

Use a trusted, closed `.olm` archive on the Mac. The reader uses OfficeIMO.Email 3.6.2 to parse the bounded ZIP/XML container and reconstructs email as MIME. OLM stores message fields rather than original transport MIME, so the output is a reconstruction. Keep the original archive and use an isolated IMAP account for evaluation.

## Provision one archive

From the repository root with .NET 10, Python 3, OpenSSL, Go, Make and Docker Desktop available, replace the example path and instance name.

```sh
export OLM_INSTANCE=sample
export OLM_STATE_ROOT="$PWD/.local"
archive="/path/to/archive.olm"
dotnet build src/olm -c Release
dotnet src/olm/bin/Release/net10.0/Olm.dll probe "$archive"
python3 -m src.tools.init --olm "$OLM_INSTANCE"
dotnet src/olm/bin/Release/net10.0/Olm.dll bind "$archive" "$OLM_INSTANCE" --allow-partial
make build
docker compose -f compose.olm.yaml up --build --wait
dotnet src/olm/bin/Release/net10.0/Olm.dll serve "$archive" "$OLM_INSTANCE" --allow-partial
```

Set `OLM_STATE_ROOT` to the same absolute directory for `src.tools.init`, Compose and the reader. Review the counts before binding. Omit `--allow-partial` only when probe reports zero unsupported items and zero warnings. Structural errors always stop publication.

Connect over IMAPS to localhost port 59993 as `archive`. The password file is `$OLM_STATE_ROOT/olm-INSTANCE/password` and the certificate is `$OLM_STATE_ROOT/olm-INSTANCE/server/cert.pem`. Trust only that certificate for this test account. The source stays on the reader host. Select the flat `OLM` mailbox in the client. The synthetic INBOX is empty.

Stop the reader with Ctrl-C and use `docker compose -f compose.olm.yaml down`. On restart, restore the same environment, initialize missing or expiring credentials, start Compose and serve again. Run bind only once. Use a unique instance and unused `OLM_IMAP_PORT` and `OLM_RELAY_PORT` values for another archive.

## Limits and fidelity

- The reader loads the complete file into private memory, verifies a second read and retains detached messages and attachment bytes until exit. A later file change cannot alter the active view.
- Only ordinary IPM.Note email is published. Contacts, appointments, other Outlook items and conversion failures count as unsupported. Read warnings require partial-mode consent.
- The archive is limited to 512 MiB compressed input and 512 MiB decoded ZIP content, with at most 100,000 items and 10,000 folders. Each XML entry, message and attachment is limited to 64 MiB, with at most 1,024 attachments per message. The index is limited to 32 MiB. These limits do not bound total process memory.
- EML serialization permits only OfficeIMO diagnostic `EMAIL_OLM_METADATA_NOT_REPRESENTED`, covering retained OLM XML properties with no MIME representation. Any other write diagnostic excludes the message.
- UIDs follow ordinal source item identifiers. A per-instance manifest binds the archive hash, OfficeIMO renderer identity, UIDVALIDITY, arrival time and descriptor mapping. A changed archive, renderer or runtime requires a fresh instance, client account and full sync.
- Run `make test-olm` for the native Outlook for Mac regression and `make integration-olm` for disposable Docker IMAPS restart checks. The fixture provenance and expected attachment hashes are recorded in `tests/Olm/Fixtures/README.md`.
