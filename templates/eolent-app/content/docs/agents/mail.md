# E-mail in development and in production

Reference for the line "E-mail" of [AGENTS.md](../../AGENTS.md). A module that sends e-mail (Approvals, the CRM, your own) queues the message through `IMailSender`; the **mail module** delivers it after the commit through one SMTP relay that the operator sets. This application does not start with the mail module: add it when the first module needs it.

**Add it** (a package `Eolent.Mail` and `Eolent.Jobs` in `src/AppPrefix.Host/AppPrefix.Host.csproj`, at this application's Eolent version):

```csharp
// in AddEolent(modules => { ... }):
modules.AddModule(new JobsModule());
modules.AddModule(new MailModule());
// next to the other builder.Services lines:
builder.Services.AddEolentOutgoingAddresses(builder.Configuration);
builder.Services.AddEolentJobs();
// next to the other app.MapEolent... lines:
app.MapEolentJobs();
```

Then add a migration (`eolent migrations add Mail`): the module has the table `eolent_mail_messages`.

## In development: a mail catcher, nothing leaves the machine

Run any SMTP catcher on this machine (for example `docker run -d -p 127.0.0.1:1025:1025 -p 127.0.0.1:8025:8025 axllent/mailpit`, SMTP on 1025 and a web page of the caught mail on 8025) and tell the host where it is, **in the environment of the host process**:

```bash
export Mail__DevRelay__Host=localhost
export Mail__DevRelay__Port=1025
# optional; the default sender is noreply@example.test, a domain that is never deliverable
export Mail__DevRelay__SenderAddress=noreply@example.test
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/AppPrefix.Host
```

`Mail:DevRelay` is read **only when `ASPNETCORE_ENVIRONMENT` is `Development`** and only while the setting `Mail.Smtp.Host` is empty; with it the host sends to that host and port without encryption, from the sender above (or from `Mail.Sender.Address` when you set one), and exempts exactly that host and port from the check of outgoing addresses, which would otherwise refuse a loopback address. You set no `Mail.Smtp.*` setting, no `Mail.Sender.*` setting and no `Eolent:OutgoingAddresses:Exempt`. In any other environment the section is ignored, so a message queued there ends `Failed / not-configured` until the operator's settings exist.

Use addresses ending in `.test` for the people of a development story, so a message could never be delivered to a real person even if the catcher were replaced by a real relay.

## In production: the operator's relay

Set these settings (`PUT /api/v1/settings/<name>`, permission `Settings.Settings.Manage`, global level):

| Setting | Value |
|---|---|
| `Mail.Smtp.Host`, `Mail.Smtp.Port` (default 587) | the relay; an empty host means mail is off and every message ends `Failed / not-configured` |
| `Mail.Smtp.Security` | `starttls` (default); `none` is refused outside Development |
| `Mail.Smtp.User`, `Mail.Smtp.Password` | the login, when the relay needs one (the password is a secret setting) |
| `Mail.Sender.Address`, `Mail.Sender.Name` | the `From` of the messages (a valid address is required); a tenant may set its own only in a domain listed in `Mail.Sender.TenantDomains` |

A relay on a private network also needs `Eolent:OutgoingAddresses:Clients:mail:AllowedNetworks` (for example `Eolent__OutgoingAddresses__Clients__mail__AllowedNetworks__0=10.20.0.0/16`). A Production host refuses to start with `Eolent:OutgoingAddresses:Exempt`. The module's own guide is `src/Eolent.Mail/AGENTS.md` in the Eolent repository (and in the NuGet package's README).
