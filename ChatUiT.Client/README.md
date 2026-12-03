# ChatUiT.Client

The ChatUiT web app: React 19, TypeScript, Vite and ui-sdk. It signs in with MSAL and calls the server in `ChatUiT.Server` over `/api` and the SignalR hub `/apphub`. The help pages shown in the app are Markdown files in `public/docs/`, one folder per language.

## Commands

Install the npm packages once:

```bash
npm install
```

| Command | What it does |
| --- | --- |
| `npm run dev` | Starts the Vite dev server on https://localhost:54979. It proxies `/api` and `/apphub` to the server. |
| `npm run build` | Type checks with `tsc -b` and builds the app into `dist/`. |
| `npm run lint` | Runs ESLint. |
| `npm run preview` | Serves the built app from `dist/`. |

## With the server

The client is not run on its own. Start the server, and the server starts the Vite dev server through the ASP.NET Core SPA proxy. See the repository [README](../README.md#run-locally).

`ChatUiT.Server.csproj` references `ChatUiT.Client.esproj`. `dotnet publish` of the server builds the client and puts the built app in the publish output, where the server serves it as static files.
