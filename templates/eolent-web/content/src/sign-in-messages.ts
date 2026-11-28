// The texts of the sign-in form, by culture (registered in the catalog of src/modules/index.ts); the button uses the shell's own "shell.session.signIn".
export const signInMessages = {
  en: {
    "signin.email": "E-mail address",
    "signin.password": "Password",
  },
  cs: {
    "signin.email": "E-mailová adresa",
    "signin.password": "Heslo",
  },
} as const;
