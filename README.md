# ChatUiT

ChatUiT is UiT's AI chat service. Users sign in with their UiT account and chat with the language models and assistants the service offers. It runs in the browser and as an add-in in Word, Excel, PowerPoint and Outlook.

## Features

- Chat with models from Azure OpenAI, Microsoft Foundry, Anthropic and other OpenAI-compatible hosts. Admins add endpoints and models in the app.
- Assistants with their own instructions, files and tools. Users make private assistants and share them. Admins make system assistants for roles and Entra groups.
- File upload. PDF, Word, PowerPoint, Excel, images and text files are converted for the model. The original files are kept in Azure Blob Storage.
- Image generation.
- Tools and agents, including a Microsoft 365 agent that works with mail, calendar, Teams, OneDrive, OneNote, Planner and To Do on the user's behalf. Tools that write or send ask the user for approval first.
- A training course users complete before they start chatting, with a certificate.
- Admin pages for models, endpoints, assistants, groups, tools, agents and settings, and usage insights from Application Insights.
- An OpenAI Responses-compatible API at `/api/v1`, used by the Office add-in.
- Chat content encrypted with a per-user key from Azure Key Vault.
- Help pages and UI in English and Norwegian.

## Repository layout

| Folder | Contents |
| --- | --- |
| `ChatUiT.Server/` | ASP.NET Core server: REST API, Responses API, SignalR hub (`/apphub`), and the static files of both front ends. |
| `ChatUiT.Server.Tests/` | xUnit tests for the server. |
| `ChatUiT.Client/` | The web app (React, TypeScript, Vite, ui-sdk). |
| `ChatUiT.Office/` | The Office add-in (React, TypeScript, webpack, Fluent UI). See its [README](ChatUiT.Office/README.md). |
| `docs/` | Developer documentation. |

## Tech stack

- .NET 10, ASP.NET Core, SignalR
- Azure Cosmos DB (data), Azure Blob Storage (files), Azure Key Vault (encryption keys), Application Insights (telemetry)
- Microsoft Entra ID for sign-in (Microsoft.Identity.Web on the server, MSAL in the front ends)
- React 19 and TypeScript in both front ends

## Prerequisites

- .NET 10 SDK
- Node 22.15 or later
- A trusted ASP.NET Core dev certificate: `dotnet dev-certs https --trust`
- An Azure sign-in (for example `az login`) with access to the Cosmos DB account, the storage account and the Key Vault in `ChatUiT.Server/appsettings.json`. The server reaches them with `DefaultAzureCredential`.
- The server's .NET user secrets

## Configuration

`ChatUiT.Server/appsettings.json` holds the non-secret settings:

| Section | Purpose |
| --- | --- |
| `EntraId` | App registration used to sign users in. |
| `CosmosNoSql` | Cosmos DB account. |
| `BlobStorage` | Storage account for chat and assistant files. |
| `KeyVault` | Key Vault with the per-user chat keys. |
| `Insights` | Application Insights resource for the insights page. |
| `Tools` | Limits for tool calls. |
| `AllowedOrigins` | Origins allowed by CORS in development. |

Secrets are kept in .NET user secrets locally. Models and endpoints are stored in the database and managed on the admin pages.

### Entra ID checklist

- **Client secret or certificate** on the API app registration. A secret goes in user secrets as
  `EntraId:ClientSecret`, a certificate as `EntraId:ClientCertificates`.
  On-Behalf-Of needs it; without it every tool with `RequiredScopes` reports consent required forever.
- **Graph delegated permissions** on the same registration. The SPA and the API share one registration, so consent
  granted in the browser covers the exchange. The scopes are declared in
  `ChatUiT.Server/Services/Agents/M365/M365Scopes.cs`. A `_write` toolbox is the Write child of the toolbox with the
  same name.
  - `User.Read`: `m365_people`, `teams_write`, and the knowledge source `m365_unread_chats`
  - `User.ReadBasic.All`: `m365_people`, `outlook_mail_write`, `outlook_calendar_write`, `teams_write`, `files_write`, `tasks_write`
  - `People.Read`: `m365_people`, `outlook_mail_write`, `outlook_calendar_write`, `teams_write`, `files_write`, `tasks_write`
  - `Contacts.Read`: `m365_people`, `outlook_mail_write`, `outlook_calendar_write`, `teams_write`, `files_write`, `tasks_write`
  - `Presence.Read.All`: `m365_people`
  - `Calendars.Read`: `outlook_calendar`, and the knowledge source `m365_today_schedule`
  - `Calendars.Read.Shared`: `outlook_calendar`
  - `Calendars.ReadWrite`: `outlook_calendar_write`
  - `Chat.ReadBasic`: `outlook_calendar`, `teams`, `teams_write`
  - `Chat.Read`: `teams`, and the knowledge source `m365_unread_chats`
  - `Chat.Create`: `teams_write`
  - `ChatMessage.Send`: `teams_write`
  - `Team.ReadBasic.All`: `teams`, `teams_write`
  - `Channel.ReadBasic.All`: `teams`, `teams_write`
  - `ChannelMessage.Read.All`: `teams`, `teams_write`
  - `ChannelMessage.Send`: `teams_write`
  - `Files.ReadWrite.All`: `files`, `files_write`, `outlook_mail_write`
  - `Sites.Read.All`: `files`, `onenote`
  - `Mail.Read`: `outlook_mail`, and the knowledge source `m365_recent_mail`
  - `Mail.Read.Shared`: `outlook_mail`
  - `Mail.ReadWrite`: `outlook_mail_write`
  - `Mail.Send`: `outlook_mail_write`
  - `OnlineMeetings.Read`: `outlook_calendar`
  - `OnlineMeetingTranscript.Read.All`: `outlook_calendar`
  - `OnlineMeetingArtifact.Read.All`: `outlook_calendar`
  - `Tasks.ReadWrite`: `tasks`, `tasks_write`, and the knowledge sources `m365_todo_tasks` and `m365_planner_tasks`
  - `Notes.Read.All`: `onenote`
  - `Notes.ReadWrite.All`: `onenote_write`
- **Graph application permission** `Group.ReadBasic.All` on the same registration, with admin consent. The group
  picker on the admin pages looks up groups with the API's own identity in
  `ChatUiT.Server/Services/Directory/GroupDirectoryService.cs`.
- **Groups claim**: in Token configuration add the `groups` claim for access tokens, and choose
  "Groups assigned to the application". Users are in many groups; the unrestricted claim overflows at about 200
  and Entra then sends an overage marker instead, which the server treats as no groups.
- **Assign groups** to the enterprise application, then paste each group's object id into the tool's policy in the
  admin page.

## Run locally

Install the web app's npm packages once:

```bash
cd ChatUiT.Client && npm install
```

Start the server from the repository root:

```bash
dotnet run --project ChatUiT.Server --launch-profile https
```

In Visual Studio, open `ChatUiT.sln`, set `ChatUiT.Server` as the startup project and start it with the `https` profile.

The server listens on https://localhost:7254. It starts the Vite dev server for the web app through the ASP.NET Core SPA proxy, and the web app is served on https://localhost:54979. In development the server also serves Swagger UI at `/swagger`.

Office add-in, with the server running:

```bash
cd ChatUiT.Office && npm install && npm run start:word
```

`start:excel`, `start:powerpoint` and `start:outlook` open the other apps. See the add-in's [README](ChatUiT.Office/README.md) for details.

## Tests and checks

Server tests:

```bash
dotnet test ChatUiT.Server.Tests
```

Web app, in `ChatUiT.Client/`:

```bash
npm run lint
```

```bash
npm run build
```

Office add-in, in `ChatUiT.Office/`: `npm run typecheck`, `npm run lint`, `npm run test:fixtures` and `npm run validate`.

## Build for production

```bash
dotnet publish ChatUiT.Server/ChatUiT.Server.csproj -c Release -o publish
```

The output holds the server, the built web app and the built Office add-in. The server runs from the output with:

```bash
dotnet publish/ChatUiT.Server.dll
```

## Deploy

A push to `master` runs [.github/workflows/master_chatuit-v3.yml](.github/workflows/master_chatuit-v3.yml). It builds the solution, publishes the server with the web app and the add-in in one package, and deploys it to the `ChatUiT-V3` Azure Web App. The service is reached at https://ki-beta.uit.no.

The Office add-in manifests are uploaded once in the Microsoft 365 admin center, and again only when a manifest changes. See the add-in's [README](ChatUiT.Office/README.md#distribution).

## Documentation

- [docs/tools.md](docs/tools.md): tools, agents and access control.
- [docs/error-codes.md](docs/error-codes.md): error codes and how to find a request in Application Insights.
- [docs/design-system.md](docs/design-system.md): design rules for the web app.
- `ChatUiT.Client/public/docs/`: the user help pages shown in the app.
