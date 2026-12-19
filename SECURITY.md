# Security Policy

## Supported versions

Security fixes are made for the latest published release of AudioAuditor (the Windows app and the command-line tool). Older releases do not receive patches. If you are on an older version, update first and check whether the problem still happens.

## Report a vulnerability

Please report security problems privately, not in a public issue.

1. Open the repository's **Security** tab.
2. Choose **Report a vulnerability**.
3. Describe the problem using the checklist below.

This opens a private advisory that only you and the maintainer can see. Nothing is published until a fix is ready.

Please include:

- The AudioAuditor version and whether it was the Windows app or the command-line tool
- Your operating system
- What you did, what you expected, and what happened instead
- A proof of concept if you have one. A small generated or redistributable audio file is ideal; do not attach private recordings or real credentials
- What you think the impact is

## What to expect

- You will get an acknowledgement within about a week.
- If the report is confirmed, a fix is prepared privately and released in a new version. You will be credited in the advisory unless you prefer to stay anonymous.
- If the report is not a security problem, you will get an explanation of why.

AudioAuditor is maintained by one person, so timelines can vary. Please allow a reasonable time for a fix before sharing details publicly.

## What counts as a security issue

Examples of reports that are in scope:

- Opening a crafted audio file, playlist, archive, or tag causing code execution, a crash that can be controlled, or reads or writes outside the expected files
- Bypassing the update checks, so an unverified or tampered download is installed
- Exposure or leakage of stored credentials, API keys, or scrobbling sessions
- Unexpected network requests that send library data when Offline Mode or the relevant setting is off
- Weaknesses in how the app launches or handles external tools such as FFmpeg

## What does not count

- Bugs that only affect the accuracy of a verdict or measurement (open a normal issue instead)
- Problems that require the attacker to already control your computer or your user account
- Issues in third-party tools or services that AudioAuditor does not ship or control (report those to their maintainers)
- Missing hardening that has no demonstrated impact

## Verifying downloads

Official downloads are published on the project's GitHub Releases page. Before running a download, compare its SHA-256 hash with the matching `.sha256` file. If they differ, discard the download.
