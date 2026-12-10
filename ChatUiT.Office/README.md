# ChatUiT for Office

The ChatUiT assistant as a task pane in Word, Excel, PowerPoint and Outlook on Windows and Mac desktop. The pane talks to the ChatUiT server's Responses API. Every app uses the server agent `office` and sends its own tools and instructions with every request.

## Layout

- `src/chat/` has the conversation engine and the chat UI. It uses no host API (enforced by lint), so the Teams side panel can reuse it.
- `src/office/` has everything that uses Office.js:
  - `taskpane/` is the one page every Office app loads.
  - `hosts.ts` picks the app and checks its API sets.
  - `shared/` has what the apps share.
  - `word/`, `excel/`, `powerpoint/` and `outlook/` each have an `adapter.ts` and `tools/`.
- `manifests/office.xml` covers Word, Excel and PowerPoint. `manifests/outlook.xml` covers Outlook.
- `environments.js` has the dev and prod URLs, manifest IDs and names.
- `fixtures/` has the conversation tests.

## Development

Requirements: Node 22.15 or later, Microsoft 365 Apps (current channel), and the ChatUiT server running locally from the same checkout (`node scripts/dev.mjs` in the repository root, or `dotnet run --launch-profile https` in `../ChatUiT.Server`, which listens on https://localhost:7254). The dev server serves the pane on https://localhost:3000 and forwards `/api` to the server that `scripts/dev.mjs` started in this checkout, else to https://localhost:7254.

Only one checkout can run the add-in at a time. Port 3000 is fixed because Entra matches the add-in's `brk-multihub://localhost:3000` redirect URI including the port. `npm run start:word` reuses a dev server that already runs on port 3000, even one from another worktree, so stop that one first (`npm run stop` there).

| App | Windows | Mac |
| --- | --- | --- |
| Word | `npm run start:word` | `npm run start:word` |
| Excel | `npm run start:excel` | `npm run start:excel` |
| PowerPoint | `npm run start:powerpoint` | `npm run start:powerpoint` |
| Outlook | `npm run start:outlook` | `npm run dev-server`, then in Outlook: Get Add-ins > My add-ins > Add a custom add-in > Add from file > `manifests/outlook.xml` |

`npm run stop` stops the dev server and removes the sideloaded add-ins.

Checks: `npm run typecheck`, `npm run lint`, `npm run test:fixtures` and `npm run validate`.

## Distribution

The ChatUiT server serves the add-in under `/office/`. `dotnet publish` of `ChatUiT.Server` runs `npm run build` here and copies `dist/` into its `wwwroot`, so every ChatUiT deploy ships the add-in too.

One build serves every deployment. A production build has no URLs of its own: the pane calls the API on the server that serves it, and it reads the app registration from the server's `/api/client-config.js`.

There is one add-in, named "ChatUiT". Its IDs and name are the prod values in `environments.js`, and the IDs must never change. "ChatUiT Dev" has its own IDs, so it can be installed next to it.

`npm run build` writes the manifests to `dist/office/` as templates (`office.template.xml`, `outlook.template.xml` and `chatuit-teams.template.zip`), with the prod IDs and name and with placeholders where the dev manifests have their URLs. The server fills them from the settings of its web app or slot and serves them at `/office/office.xml`, `/office/outlook.xml` and `/office/chatuit-teams.zip`:

| Setting | Value |
| --- | --- |
| `OfficeAddin__AddinUrl` | Where the server serves the add-in, such as `https://<host>/office/` |
| `OfficeAddin__AppUrl` | The ChatUiT web app, which the Teams app opens as its personal tab |

Without one of the required settings the server answers the manifest downloads with an error that names it.

Upload `office.xml` and `outlook.xml` once in the Microsoft 365 admin center under Integrated apps. After that, a deploy reaches users without a new upload. Only manifest changes need one, and so does a change to the deployment's `OfficeAddin` settings.

Upload `chatuit-teams.zip`, the Teams app package, once in the Teams admin center under Teams apps > Manage apps > Upload new app. It holds `manifests/teams/manifest.json` with the deployment's values and the two icons. The Teams app loads the ChatUiT web app and the meeting side panel from the server, so a deploy reaches users without a new upload. Only changes in `manifests/teams/` or in the deployment's `OfficeAddin` settings need one. Raise `version` in `manifest.json` first, because the manifest schema says that changes to the manifest should cause a version change. Upload the new package from the app's details page in Teams apps > Manage apps with Upload file.
