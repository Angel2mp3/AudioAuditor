## What problem does this solve?

<!-- Describe the problem or the behavior being added. Link the related issue if there is one. -->

## What changed?

<!-- Keep it to one focused change. Mention anything intentionally left out. -->

## How was it checked?

<!-- Steps you ran, expected result, and actual result. For analysis changes, name the sample format and the measurements you expect. -->

- [ ] `dotnet build "Audio Quality Checker.sln"` succeeds
- [ ] `dotnet test "Audio Quality Checker.sln" -c Release` passes
- [ ] I opened the app or CLI and exercised the affected behavior
- [ ] For persistence changes, I closed and reopened the app to confirm the setting survives
- [ ] For UI changes, window-only screenshots are attached (not the full desktop)

## Checklist

- [ ] The change is one focused piece of work, with no unrelated formatting
- [ ] Shipping Windows files are not moved or renamed; shared changes keep existing Windows behavior
- [ ] No private recordings, credentials, logs with personal paths, or build output are included
- [ ] I read [CONTRIBUTING.md](../CONTRIBUTING.md)
