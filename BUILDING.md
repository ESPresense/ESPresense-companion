# Building

Install the .NET 8 SDK, Node.js 22, and pnpm (`npm install -g pnpm`). From the repository root, install the UI dependencies once and start the app with hot reload.

```bash
pnpm -C src/ui install
./watch
```

Open [localhost:5279](http://localhost:5279/). The backend starts Vite and redirects the browser to port 44490. Vite proxies `/api` and `/ws` to the backend. In production, ASP.NET Core serves the compiled UI directly.

Use `dotnet run --project src` to run without hot reload. Bare `dotnet watch` can override the SPA proxy startup settings and leave the UI returning 404. The `./watch` wrapper disables .NET browser refresh so Vite can handle it.

## Build and test

```bash
dotnet build
dotnet test
pnpm -C src/ui build
pnpm -C src/ui check
pnpm -C src/ui lint
pnpm -C src/ui test:unit --run
# On first setup and after Playwright upgrades
pnpm -C src/ui exec playwright install --with-deps
pnpm -C src/ui test
```

## Companion preview: a UI branch against a running companion
To try a UI change on real data without building an image or running the backend, point the Vite dev server at a running companion (for example the Home Assistant add-on on port 8267):

```bash
cd src/ui
COMPANION_URL=http://companion.local:8267 DEV_ALLOWED_HOSTS=dev.local pnpm start
```

Replace `companion.local` with the companion’s hostname. For a custom preview URL such as `http://dev.local:44490/`, include the hostname (`dev.local`) in `DEV_ALLOWED_HOSTS` even when browsing on the development machine. For `http://localhost:44490/`, you can omit `DEV_ALLOWED_HOSTS`.

Vite proxies `/api` and `/ws` to the running companion. Changes to node settings, calibration resets, and restarts affect the live system. Stop the dev server when done.

## Alpha: run a PR's image on a Home Assistant install

For automatic deployment, install `scripts/alpha-forced-command` and `scripts/alpha-remote` side by side on the Home Assistant host. Configure Crow’s SSH key to run the forced command as described in [the script](scripts/alpha-forced-command). Update the installed copies when either script changes. Crow sends only the image tag over SSH.

Configure the Crow secrets `alpha_ssh_config`, `alpha_ssh_key`, and `alpha_known_hosts` as described in [the alpha workflow](.crow/alpha.yaml). The SSH config needs a `Host alpha` entry that uses `~/.ssh/alpha` as its key.

Apply the `alpha` label to a PR from this repository that includes `.crow/alpha.yaml`. GitHub requests a deployment on each push while the label remains. Crow waits for the image, then the host swaps the add-on image and restarts the add-on. Check the deployment status in the PR timeline to confirm the swap. The `Alpha / request` check only confirms the request.

For a manual test, install and authenticate the GitHub CLI (`gh`) and make sure `curl` and `ssh` are available locally. Run the commands from the repository root. The helper uses `gh pr view` to find the PR commit and `curl` to wait for its image. Use an SSH account with noninteractive access to `docker` and `ha` on the host. The local helper sends its copy of `scripts/alpha-remote` over SSH. Replace the host and PR number below and run the commands in the same shell.

```bash
export ALPHA_HOST=your-ha-host
scripts/alpha 123
scripts/alpha status
# After testing, restore the released image
scripts/alpha off
```

Remove the `alpha` label before restoring the release to prevent another deployment on the next push. The Supervisor still reports the release version during testing. The next add-on update also replaces the PR image.

## Release channels and image tags

| Channel | Built from | Image tags (`espresense/espresense-companion`) | Home Assistant |
|---|---|---|---|
| PR | each push to a PR in this repo | `pr-<number>`, `pr-<number>-<sha7>` | — |
| Edge | each merge to `main` | `edge`, `main-<sha7>` | — |
| Beta | a `vX.Y.Z-beta.N` prerelease | `X.Y.Z-beta.N`, `beta` | ESPresense Companion - BETA add-on |
| Stable | a `vX.Y.Z` release | `X.Y.Z`, `latest` | ESPresense Companion add-on |

PR and edge images never move `beta`, `latest` or a version tag. Pin a soak to `pr-<number>-<sha7>` or `main-<sha7>`.

Releasing is one workflow, **Actions → Release → Run workflow**:

- **beta** tags `main` (or the `ref` you give) as the next `vX.Y.Z-beta.N` prerelease, where `X.Y.Z` is Release Drafter's draft version. Its notes list the PRs new since the previous beta.
- **stable** publishes the draft as `vX.Y.Z` at the newest beta's commit, so stable is exactly what beta users ran. The notes drop PRs merged after that commit. Pass `ref` to release a different commit of `main`.

Both build the image and notify `ESPresense/hassio-addons`, which moves the add-ons. Prereleases skip the ESPresense.com notification. Publishing a release by hand in the GitHub UI still works; tick "Set as a pre-release" and name it `vX.Y.Z-beta.N` for a beta. To preview either button, run `DRY_RUN=1 .github/scripts/release.sh beta|stable [ref]` locally.

## Running read-only against a live broker

To debug against your real MQTT broker without a dev instance changing anything, set `read_only: true` in the dev config's `mqtt` section, with a `client_id` that differs from your production Companion (the broker disconnects one of two clients sharing an ID):

```yaml
mqtt:
  client_id: espresense-companion-dev
  read_only: true
```

A read-only client still subscribes to everything, but publishes nothing: no `espresense/companion/status`, no last will, no discovery, no node settings. Each publish it skips is logged as `ReadOnly, would have sent to <topic>: <payload>`. For backward compatibility a `client_id` containing `read` (any case) also enables read-only mode, but that heuristic is deprecated: it logs a warning at startup and will be removed, so set `read_only: true` explicitly.

## Logging and JSON conventions

Two rules, each enforced by a test under `tests/ESPresense.Companion.Tests/Conventions/` (#1846):

**Logging.** Take an `ILogger<T>` in the constructor. The static `Serilog.Log` is for the `Program.cs` bootstrap only: it can't be asserted in tests, and its entries have no `SourceContext`, so Serilog's per-namespace minimum levels don't apply to them. Tests can assert on what a class logs with `FakeLogger<T>` (`Microsoft.Extensions.Diagnostics.Testing`). A class that constructs other types hands them a logger from its own `ILoggerFactory`, so what it builds still logs under its own category: `DeviceTracker` gives the devices it creates an `ILogger<AutoDiscovery>`, and `ScenarioFactory` gives each locator type its own. A type built without a logger discards its entries (`NullLogger`), which is what the simulation tools and the log-assertion-free tests rely on. Message templates use named placeholders (`{NodeId}`), never numeric ones: `Microsoft.Extensions.Logging` binds placeholders to arguments by position, so `{1}` takes the first argument, unlike Serilog's `Log.*`, where it is an index. To log an object, destructure it (`{@settings}`) rather than serializing it inside the call: Serilog escapes line breaks on the way out, so destructuring is the form that can't forge a log line, it keeps the value queryable in the sink, and it costs nothing when the level is off (Serilog checks the level before it destructures; a `JsonSerializer.Serialize` argument runs either way). One limit: destructuring reflects over properties and never consults the JSON attributes, so the `[JsonIgnore]` that keeps the broker password out of every JSON boundary does not reach logs. Never `{@}` a `Config` or `ConfigMqtt`.

**JSON.** System.Text.Json for everything the Companion owns, using the shared options in `JsonDefaults` rather than a `new JsonSerializerOptions` per call:

| Options | Boundary |
| --- | --- |
| `JsonDefaults.Web` | REST API (applied to ASP.NET's own options in `Program.cs`) and MCP tools and resources, which return exactly the REST JSON (#1849) |
| `JsonDefaults.WebSocket` | `/ws` events and commands |
| `JsonDefaults.Mqtt` | what the Companion publishes to MQTT: HA discovery, telemetry, device settings |
| `JsonDefaults.Verbatim` | the MQTT `last_seen` stamp and firmware-update progress frames |
| `JsonDefaults.MqttRead` | reading JSON other publishers wrote to MQTT: node reports and telemetry, device settings, HA discovery, device attributes |

They differ on purpose: each reproduces what its boundary has always sent (REST enums are strings, WebSocket enums are numbers). The MQTT ones reproduce Newtonsoft's output byte for byte, including its string escaping and its `2.0`-style doubles, through the converters in `Converters/NewtonsoftCompatible.cs`. Changing any of them is a wire-format change.

`MqttRead` parses as leniently as Newtonsoft did (case-insensitive names, numbers in strings and strings in numbers, comments, trailing commas); `MqttReadCompatibilityTests` compares it with Newtonsoft over representative payloads, and can run over a `mosquitto_sub -v` capture of your own (`MQTT_CAPTURE=capture.txt`). Names a node sends that differ from the API's (`NodeTelemetry`: `ver`, `firm`, `memFrag`) are given with `[MqttName]`, which only `MqttRead` reads, so the REST and MCP output keeps `version`, `firmware` and `memoryFragmentation`.

Newtonsoft.Json remains only here, and `NewtonsoftConventionTests` fails if it spreads:

- **HA Supervisor API** (`Program.cs`: `FlurlHttp.Clients.UseNewtonsoft()`, used by `SupervisorConfigLoader`). A third-party contract: the Supervisor returns `port` as a number into a string member, which Newtonsoft coerces and System.Text.Json would reject.

Join us on discord for development talk: [https://discord.gg/jbqmn7V6n6]
