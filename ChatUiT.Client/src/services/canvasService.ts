import apiService from "./apiService";

export interface CanvasStatusDto {
  configured: boolean;
  connected: boolean;
}

/** The message type the Canvas callback page posts to the window that opened it. */
export const CANVAS_SIGN_IN_MESSAGE = "chatuit-canvas-sign-in";

export function getCanvasStatus(): Promise<CanvasStatusDto> {
  return apiService<CanvasStatusDto>("/api/canvas/status");
}

/** The Canvas sign-in address, with this client's origin as the base of the redirect URI. */
export async function getCanvasAuthorizeUrl(): Promise<string> {
  const response = await apiService.post<{ url: string }>("/api/canvas/authorize-url", { origin: window.location.origin });
  return response.url;
}

export function completeCanvasSignIn(code: string, state: string): Promise<CanvasStatusDto> {
  return apiService.post<CanvasStatusDto>("/api/canvas/complete", { code, state });
}
