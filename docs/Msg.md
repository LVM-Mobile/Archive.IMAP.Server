# Outlook MSG reader

Use trusted, closed Outlook `.msg` files on the Mac. The experimental reader accepts one file or a directory tree and reconstructs MIME from Outlook properties. Keep the original files. Reconstruction does not certify original message bytes, signatures or complete recovery. Use an isolated IMAP account for evaluation.

## Provision one collection

From the repository root with .NET 10, Python 3, OpenSSL, Go, Make and Docker Desktop available, replace the example path and instance name.

```sh
export MSG_INSTANCE=sample
export MSG_STATE_ROOT="$PWD/.local"
archive="/path/to/messages"
dotnet build src/msg -c Release
dotnet src/msg/bin/Release/net10.0/Msg.dll probe "$archive"
python3 -m src.tools.init --msg "$MSG_INSTANCE"
dotnet src/msg/bin/Release/net10.0/Msg.dll bind "$archive" "$MSG_INSTANCE"
make build
docker compose -f compose.msg.yaml up --build --wait
dotnet src/msg/bin/Release/net10.0/Msg.dll serve "$archive" "$MSG_INSTANCE"
```

Set `MSG_STATE_ROOT` to the same absolute directory for `src.tools.init`, Compose and the reader. Review the counts before binding. If unsupported items exist, both bind and serve require an explicit trailing `--allow-partial`. Structural errors always stop publication.

Connect over IMAPS to localhost port 49993 as `archive`. The password file is `$MSG_STATE_ROOT/msg-INSTANCE/password` and the certificate is `$MSG_STATE_ROOT/msg-INSTANCE/server/cert.pem`. Trust only that certificate for this test account. The source files stay on the reader host. Select the flat `MSG` mailbox in the client. The synthetic INBOX is empty.

Stop the reader with Ctrl-C and use `docker compose -f compose.msg.yaml down`. On restart, restore the same environment, initialize missing or expiring credentials, start Compose and serve again. Run bind only once. Use a unique instance and unused `MSG_IMAP_PORT` and `MSG_RELAY_PORT` values for another collection.

## Limits and identity

- The reader loads every `.msg` file into private memory, verifies a second read and retains that snapshot until exit. Symbolic links are skipped during directory enumeration. All accepted messages appear in one flat mailbox.
- Only ordinary IPM.Note items with supported by-value attachments are candidates. Protected classes, embedded messages, linked attachments, RTF-only messages and Outlook templates are excluded or rejected conservatively.
- A collection may contain at most 100,000 files and 512 MiB in total. Each file and reconstructed wire message is limited to 64 MiB. The index is limited to 32 MiB. These limits do not bound total process memory.
- UIDs follow the ordinal order of relative source paths. A per-instance manifest binds the complete source digest list, renderer identity, UIDVALIDITY, arrival time and descriptor mapping. A changed collection, renderer or runtime requires a fresh instance, client account and full sync.
- Run `make test-msg` for generated checks and the native Outlook 16.0.20625.20174 corpus in `tests/NativeOutlook`, including Unicode text, RTF, HTML and exact attachment hashes. Run `make integration-msg` for a disposable Docker IMAPS restart test. Broader independent exports remain necessary before relying on coverage.
