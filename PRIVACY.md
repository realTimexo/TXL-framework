# Privacy Policy

**TXL · Timexo Language** — compiler, runtime template, VS Code extension, installer and website

**Effective date:** December 10, 2026 · **Last updated:** December 10, 2026

## Summary

- The TXL compiler, installer and VS Code extension **do not collect, store or transmit personal data to the project maintainer**. There is no telemetry, analytics, crash reporting, advertising or user account.
- TXL **does not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.**
- The only automatic-looking network requests are ones you start yourself: installing, running `txl --update`, building a project that references an HTTPS font, or downloading from GitHub.
- Apps you build with TXL are yours. The TXL runtime adds no tracking to them; what your app collects is decided and disclosed by you.

## 1. Who is responsible

TXL is an open-source project maintained by Timexo Neumann (“Timexo”, “we”, “us”), Germany.

- Contact for privacy questions: **contact@timexostudios.wuaze.com**
- Source code: <https://github.com/realTimexo/TXL-framework>
- Website: <https://txl.wuaze.com/>

For visitors in the European Economic Area, the United Kingdom and Switzerland, the maintainer is the data controller for the website described in section 4. For everything else in this policy (the software), the maintainer does not receive or process your data at all.

## 2. The software (compiler, installer, extension)

### 2.1 What stays on your computer

The TXL command-line tool (`txl`) reads the `.txl` source files, `info.json` and media files in the project folder you point it at, and writes build output to that project’s `dist` folder. These files are not uploaded anywhere by TXL. TXL keeps the following on your computer, in your user profile:

| Location | Purpose |
|---|---|
| `%USERPROFILE%\.txl\` | Compiler versions downloaded by `txl --update` |
| `%USERPROFILE%\.dotnet\tools\` | The `txl` command shim installed as a .NET global tool |
| `%USERPROFILE%\.dotnet\` (only if the TXL installer installed it) | A .NET SDK, plus a marker file recording that TXL installed it, so `txl --uninstall` can remove it |

`txl --uninstall` removes these items. Your own projects are never touched.

### 2.2 Network requests made by the software

TXL contacts the internet only in the situations below, each started by you. We do not operate any server that receives these requests; they go to the third parties named.

| When | What is contacted | What is sent |
|---|---|---|
| You run the installer script (`install.ps1` / `TXLInstaller.bat`) | `raw.githubusercontent.com`, `api.github.com` and `github.com` (GitHub, Inc.) to find and download the latest release; `dot.net` (Microsoft) only if a .NET SDK must be installed | Normal HTTPS request data (your IP address, user agent `TXL-Installer`) |
| You run `txl --update` | `api.github.com` and `github.com` (GitHub) to find and download the latest release | Normal HTTPS request data |
| You run `txl --build` on a project whose style uses an `https://` font URL | The host you wrote in your TXL file, to download the font file into your build output (public HTTPS hosts only, size-limited, limited redirects) | Normal HTTPS request data |
| You restore .NET or NuGet packages while building | NuGet / Microsoft servers, under Microsoft’s own policies | Handled by the .NET SDK, not by TXL |

The compiler never checks for updates by itself. Without you running one of these commands, it makes no network request.

### 2.3 VS Code extension

The TXL VS Code extension (`timexo.txl-language`) provides highlighting, snippets, completion, hover help, formatting and a project preview. It runs locally. It does not send your code, file names or usage data to us. Visual Studio Code and the Marketplace have their own telemetry and privacy settings, which are governed by Microsoft’s policies and are outside our control.

## 3. Apps you build with TXL

TXL compiles your `.txl` source into a Windows (WPF) application that **you** publish. Please note:

- **We receive nothing from your app.** The generated app does not report back to the TXL project.
- **You are responsible for your app.** If you use features that handle or transmit data, you decide what is collected and are responsible for informing your users and complying with the laws that apply to you, for example by publishing your own privacy policy.
- **Local storage.** An app’s persistent `state` is saved on the end user’s PC as a JSON file in `%LOCALAPPDATA%\TXL\<AppName>\state.json`. File actions are confined to the app’s data folder. Nothing is sent anywhere unless your app’s code does so.
- **Network-capable features.** TXL apps can optionally make HTTP GET and JSON POST requests, open TCP/UDP sockets (loopback by default), open `http(s):` and `mailto:` links, and display web content through the Microsoft Edge WebView2 Runtime (`html` / `embed`, including video embeds such as YouTube). When your app uses these, the destination servers (for example a website, API or YouTube) will receive the end user’s IP address and request data and handle it under their own privacy policies. WebView2 also stores browser data (cache, cookies) for embedded pages in a local folder, under Microsoft’s terms.
- **SQLite.** Databases created by your app are local files on the end user’s PC.

## 4. The website (txl.wuaze.com)

The project website is a static site. It uses no cookies, no analytics, no advertising or tracking scripts, no social-media widgets, no contact forms and no user accounts, and it does not load third-party fonts or libraries.

- **Server logs.** Like any web server, the hosting provider (InfinityFree / iFastNet, the operator of the `wuaze.com` free-hosting service) may automatically record technical request data such as IP address, date and time, requested page, referrer, browser user agent and HTTP status. We do not have access to these logs for individual identification and do not combine them with other data. Legal basis: our legitimate interest in a secure and functioning website (Art. 6(1)(f) GDPR).
- **Release list on the Downloads page.** A small script in your browser requests the list of recent releases from the GitHub API (`api.github.com`) so the page can show them. This sends your IP address and browser details to GitHub, Inc., which processes it under the [GitHub Privacy Statement](https://docs.github.com/en/site-policy/privacy-policies/github-general-privacy-statement). If you block the request, the rest of the page still works.
- **Links to other sites.** The website links to GitHub, Microsoft documentation and other external sites. Once you follow a link, the privacy policy of that site applies.

## 5. GitHub, releases and contributing

The source code, issues, pull requests, releases and CI run on GitHub. If you open an issue, submit a pull request, comment, star or fork, the information you submit (your GitHub username, profile information you have made public, your e-mail address in Git commits, and the content you write) is publicly visible and processed by GitHub under its own privacy statement. We use it only to respond to and manage the project. Please do not post secrets, personal data or confidential files in issues or example projects. If you want a contribution of yours removed, contact us and we will do what is possible; note that Git history and forks may be beyond our control.

## 6. Code signing

Windows release binaries may be digitally signed using a certificate provided by the [SignPath Foundation](https://signpath.org/) and the signing service of SignPath.io. Signing is done on the signed artifact only. No personal data of end users is involved or transmitted to SignPath. Information relating to the project maintainers needed for the signing service (name and e-mail address for the account) is handled under [SignPath’s privacy policy](https://signpath.io/privacy-policy) and [SignPath Foundation’s terms](https://signpath.org/terms).

## 7. E-mail you send us

If you write to the contact address above, we process your e-mail address, your message and any information you include, only to answer you and, where needed, to improve the project (Art. 6(1)(f) GDPR, or Art. 6(1)(b) if your request relates to a contract). We keep correspondence only as long as needed to handle your request and for legal retention duties, and then delete it. We do not sell or share it for marketing.

## 8. Sharing, international transfers, retention

- We **do not sell** personal data and do not use it for advertising or profiling.
- We do not share data with third parties, except when required by law, or to the service providers named above (GitHub, the web host and, for signing, SignPath), who process data under their own terms.
- GitHub and some other providers may process data in the United States or other countries outside the EEA. These providers rely on safeguards such as the EU–U.S. Data Privacy Framework and/or Standard Contractual Clauses.
- Server logs are kept by the hosting provider under its own retention schedule. We keep e-mail correspondence only as long as described in section 7.

## 9. Your rights

Under the GDPR and similar laws you may have the right to access, correct, delete or restrict processing of your personal data, to data portability, to object to processing based on legitimate interests, and to withdraw consent where processing is based on consent. Because we do not collect personal data through the software, most requests will concern e-mail correspondence or contributions you made. To exercise a right, write to **contact@timexostudios.wuaze.com**.

You also have the right to lodge a complaint with a supervisory authority, for example the data protection authority of your country or federal state in Germany (a list is available at the [BfDI](https://www.bfdi.bund.de/DE/Service/Anschriften/Laender/Laender-node.html)).

## 10. Children

TXL is a developer tool and is not directed at children under 16. We do not knowingly collect personal data from children.

## 11. Security

Release downloads use HTTPS, release packages are published on GitHub Releases, and Windows binaries may be code-signed (section 6). The software runs under your Windows user account and does not require administrator rights. Because we do not collect your data, we have no user database that could be breached. If you find a security or privacy problem, please contact us at the address above, or open a GitHub issue if it is not sensitive.

## 12. Changes to this policy

We may update this policy when TXL’s behavior changes, for example if a future version adds a feature that contacts the network. The effective date above shows the current version, and the full change history is in the Git history of this file. Material changes will be noted in the [changelog](CHANGELOG.md). Before any future release introduces data collection, this policy will be updated first and the feature will be opt-in.

## 13. Contact

Timexo Neumann · Germany
E-mail: **contact@timexostudios.wuaze.com**
