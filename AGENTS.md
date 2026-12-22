# Repository instructions

- Always update or create the relevant spec in `specs/` before changing implementation or tests. Follow Hermes Converse conventions. State the agreed behavior directly, explain why it matters, and give concrete examples. Keep design rationale in specs and code comments brief.
- Use `./watch` for backend hot reload. Bare `dotnet watch` can break the UI.
- Add regression coverage for new behavior. Before opening or reviewing a PR, run `dotnet test`, `pnpm -C src/ui lint`, and relevant UI tests.
- Include test results in the PR and screenshots or GIFs for UI changes.
