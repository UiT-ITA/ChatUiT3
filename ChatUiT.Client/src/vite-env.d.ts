/// <reference types="vite/client" />

/** The commit the client was built from. */
declare const __APP_VERSION__: string;

interface Window {
  chatuitConfig: { clientId: string; authority: string; apiScope: string };
}
