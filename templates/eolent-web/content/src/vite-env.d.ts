/// <reference types="vite/client" />

interface ImportMetaEnv {
  //#if (AuthOwn)
  readonly VITE_LOGIN_PATH?: string;
  //#else
  readonly VITE_AUTHORITY: string;
  readonly VITE_CLIENT_ID: string;
  readonly VITE_SCOPE: string;
  //#endif
}
