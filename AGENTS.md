# Repository instructions

- Use `./watch` for backend hot reload. Bare `dotnet watch` can break the UI.
- Add regression coverage for new behavior. Before opening or reviewing a PR, run `dotnet test`, `pnpm -C src/ui lint`, and relevant UI tests.
- Include test results in the PR and screenshots or GIFs for UI changes.
