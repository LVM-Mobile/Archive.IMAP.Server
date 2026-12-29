# Source and dependencies

The OLK15 adapter references the MIT-licensed
[Olk15.Reader and Olk15.Profile](https://github.com/LVM-Mobile/Olk15.Reader)
libraries through a project reference or a pinned local NuGet pair.
See [the MIT notice](licenses/Olk15.Reader). Both assemblies ship alongside the adapter.

Go module versions and checksums are in go.mod and go.sum. The Docker executable
uses go-imap, go-message and go-sasl. See the upstream notices in licenses/.
The native dependencies are declared in src/bridge/Bridge.csproj. MailKit is used
only by the optional interoperability check.

The separate PST and MSG executables use [Meziantou.Framework.Email 1.0.4](https://www.nuget.org/packages/Meziantou.Framework.Email/1.0.4)
([MIT license](https://github.com/meziantou/Meziantou.Framework/blob/d3486b2ca6ebab1345aa8dfe602e216673d3cc46/LICENSE))
and MimeKit. The separate OLM executable uses [OfficeIMO.Email 3.6.2](https://www.nuget.org/packages/OfficeIMO.Email/3.6.2),
OfficeIMO.Core and OfficeIMO.Rtf under the [MIT notice](licenses/OfficeIMO). These dependencies are restored by NuGet.

Native Outlook test fixtures and their provenance are in tests/NativeOutlook and tests/Olm/Fixtures. The optional OST binary is local-only; its hash-only observations and upstream [pst-extractor MIT notice](licenses/pst-extractor) remain with the test documentation.
