/// <reference types="vite/client" />

interface Window {
  agentJobDesktop?: {
    apiBaseUrl: string;
    isDesktop: boolean;
    platform: string;
  };
}
