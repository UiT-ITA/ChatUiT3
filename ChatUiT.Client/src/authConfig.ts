const TENANT = "https://login.microsoftonline.com/4e7f212d-74db-4563-a57b-8ae44ed05526";

// The tenant's OpenID configuration and Entra cloud aliases, as served by
// login.microsoftonline.com. MSAL reads them here instead of fetching them before sign-in.
const authorityMetadata = {
    authorization_endpoint: `${TENANT}/oauth2/v2.0/authorize`,
    token_endpoint: `${TENANT}/oauth2/v2.0/token`,
    end_session_endpoint: `${TENANT}/oauth2/v2.0/logout`,
    issuer: `${TENANT}/v2.0`,
    jwks_uri: `${TENANT}/discovery/v2.0/keys`,
};

const cloudDiscoveryMetadata = {
    tenant_discovery_endpoint: `${TENANT}/v2.0/.well-known/openid-configuration`,
    "api-version": "1.1",
    metadata: [
        {
            preferred_network: "login.microsoftonline.com",
            preferred_cache: "login.windows.net",
            aliases: ["login.microsoftonline.com", "login.windows.net", "login.microsoft.com", "sts.windows.net"],
        },
    ],
};

export const msalConfig = {
    auth: {
        clientId: "ec50c71e-1910-45bf-ba2a-eb463d80c024",
        authority: TENANT,
        redirectUri: window.location.origin,
        authorityMetadata: JSON.stringify(authorityMetadata),
        cloudDiscoveryMetadata: JSON.stringify(cloudDiscoveryMetadata),
    },
    cache: {
        cacheLocation: "localStorage",
        storeAuthStateInCookie: true,
    },
    system: {
        allowRedirectInIframe: true,    // Improves silent token acquisition
        tokenRenewalOffsetSeconds: 300  // Refresh tokens 5 minutes before expiry
    }
};

export const apiRequest = {
    scopes: ["api://ec50c71e-1910-45bf-ba2a-eb463d80c024/access_as_user"]
};

// Login asks for the API scope so the token it returns is the API token and
// the first acquireTokenSilent is served from cache. User.Read is still
// consented, but no Graph token is issued for it here.
export const loginRequest = {
    scopes: [...apiRequest.scopes, "openid", "profile"],
    extraScopesToConsent: ["User.Read"]
};