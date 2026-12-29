# Classic Outlook for Windows fixtures

Source: [OfficeIMO commit bca8440915d073d92a7785db6585ded0052c7d90](https://github.com/EvotecIT/OfficeIMO/tree/bca8440915d073d92a7785db6585ded0052c7d90/Sources/OfficeIMO.Email.Tests/Corpora/native-outlook-windows), under the MIT license in `licenses/OfficeIMO`.

Classic Microsoft Outlook 16.0.20625.20174 generated the eight Unicode MSG files and the Unicode PST through COM. The workshop records, badge image, and 2 MiB pseudorandom inventory attachment were created for this corpus. The Outlook account-free profile had no mail accounts. The generator made its own store and used reserved `.invalid` addresses. It sent no mail. Flagging an item makes Outlook record the profile's own data file, including its path, in the item's to-do store reference. The generator empties that reference before saving and fails if the profile's data file path appears in any MSG. The artifacts are otherwise native Outlook output.

`observations.json` contains the producer version, time zone, artifact SHA-256 hashes, and the values Outlook returned when it reopened each MSG or enumerated the PST. For each embedded message, Outlook reported its attachment method and display name and exported it as MSG. The corresponding original PST item supplies the independent subject, body, and next attachment observation for each of the three nested levels. The meeting request is an unsent fixture with the Outlook meeting-request class. It covers class and body recognition. Delivery, attendees, and meeting lifecycle are outside this fixture. S/MIME signing and encryption remain open for this corpus because they require certificate material.

## Regenerate

Start classic Outlook with `OUTLOOK.EXE /PIM <new-unique-profile-name>` to create a disposable profile with no accounts. Use a new output directory.

```powershell
$env:OFFICEIMO_EMAIL_OUTLOOK_INTEROP = '1'
.\Build\New-OutlookEmailOracle.ps1 -OutputDirectory $output -OutlookProfile $profile
```

Close the disposable Outlook session after generation so it releases the detached PST. Finalize the PST and manifest.

```powershell
.\Build\New-OutlookEmailOracle.ps1 -OutputDirectory $output -Finalize
```

Copy the eight MSGs, `Workshop.pst` and `observations.json` into this directory. The generator's scratch directory contains the attachment inputs. Ordinary tests read the committed artifacts without Outlook.

## Native OST

The optional native OST test uses `pstextractortest@outlook.com.ost` from [pst-extractor commit d8e521f48bc1c8c2f9661ca0eb3c17821966ae71](https://github.com/epfromer/pst-extractor/tree/d8e521f48bc1c8c2f9661ca0eb3c17821966ae71/src/__tests__/testdata), whose README declares the MIT license. Its SHA-256 is `daacd8d441428634e103b7c1e37fe1e5909256cc917551667049b5e84dfcf5f0`.

For local development, place the OST at `.local/fixtures/native-outlook/pstextractortest@outlook.com.ost` or set `OST_FIXTURE` to its path. `.local` and `*.ost` are ignored. `make test-pst` uses the default local copy automatically, skips the native OST checks when it is absent, and fails if an explicitly configured `OST_FIXTURE` is missing. The OST is excluded from test build outputs and distributed fixtures.

`ost-observations.json` was generated locally with that commit's independent TypeScript parser. Following its own fixture test's direct Root - Mailbox / IPM_SUBTREE / Inbox path avoids a damaged unrelated Reminders folder. The manifest records the seven IPM.Note subjects and the length and SHA-256 of every by-value attachment. It contains no message bodies or attachment content.
