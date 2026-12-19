# Why was somebody refused? (sign-in problems)

A person whose token the identity module cannot map to a user gets a plain `401` with no hint: the answer is the same for every reason, on purpose, so that nobody learns from it whether an address or an account exists. The **log** of the application says why.

Every refusal writes **one** line at level `Information`, from the category `Eolent.Identity.Api.IdentitySignInTransformation`:

```text
Sign-in refused: reason bound_to_other_issuer, issuer https://idp.example, tenant 0190e0a2-..., user (none)
```

The line has the reason code, the issuer string of the token, the tenant id from the token's tenant claim (or the built-in tenant of a single deployment) and the id of the Eolent user where there is one. It never has an e-mail address, a subject, a display name or a token. Find the person through the audit log, the users list or the time of the request, not through the log line.

The line is written **per refused request**: a person whose browser retries gets a line for each try, and a disabled person is answered from the per-instance cache for `Identity:PrincipalCacheDuration` (30 seconds by default) and gets the line for those requests too. If the volume is a problem, raise the level of that one category to `Warning` in the logging settings (`Logging:LogLevel:Eolent.Identity.Api.IdentitySignInTransformation`); there is no setting of its own.

## The reasons

| Reason | What it means | What to do |
|---|---|---|
| `no_user_no_invitation` | Nobody of the tenant is bound to the token's issuer and subject, no invitation waits for its verified address, and `Identity:AutoProvision` is off. | Invite the person (their address must match the one the provider verified), or turn auto-provisioning on. |
| `address_not_verified` | The token has an address, but the provider did not mark it verified, so it cannot bind an invitation. | Let the person verify the address at the provider. |
| `no_address` | The token has no address (or one longer than the module stores). | Check that the provider puts `email` and `email_verified` into the token (`Identity:Claims`). |
| `user_disabled` | The user bound to the token's issuer and subject, or holding its verified address, is disabled. Also a disabled host operator. | Enable the user, if the person should get in. The `user` field is the user's id. |
| `bound_to_other_issuer` | The user who holds the token's verified address is bound to a different issuer (and the former-issuer rule does not apply). Typical after a change of provider without the rule. | Switch on the former-issuer rule, or reset the user's sign-in (see [the rehearsal of a change of issuer](rehearsals/change-of-issuer.md)). |
| `bound_to_other_subject` | The user who holds the address is bound to the same issuer with another subject: the person has a second account at the provider. | Reset the user's sign-in, or sign in with the first account. |
| `former_issuer_until_passed` | The user is bound to `Identity:FormerIssuer:Issuer`, but `Identity:FormerIssuer:Until` has passed. | Reset the user's sign-in, or extend `Until` (at most 90 days ahead). |
| `former_issuer_user_not_active` | The former-issuer rule is on and the user is bound to the former issuer, but the user is disabled. | Enable the user first. |
| `former_issuer_address_not_users` | The rule is on, but the token's address is not the user's, or the user's address is a made-up one (`.invalid`). | Reset the user's sign-in with the new address. |
| `former_issuer_administrator_not_listed` | The rule is on, but the user holds the tenant administrator role and the address is not under `Identity:FormerIssuer:Administrators`. | List the address and restart, or reset the sign-in. |
| `address_taken` | The address that a new user would get belongs to another user. | Find the other user of the address. |
| `auto_provision_limit` | `Identity:AutoProvisionLimitPerMinute` new users of the tenant were created in the minute. | Wait, or raise the limit. |
| `unknown_tenant` | The tenant claim names a tenant that the directory does not have. | Check the tenant claim of the provider and the tenant id. |
| `tenant_claim_invalid` | The tenant claim is not a UUID. | Check the provider's claim. |
| `no_tenant_claim_no_host_operator` | A multi deployment: the token has no tenant claim and no host operator is bound to its issuer and subject. | A tenant user's token needs the tenant claim; a host operator is created by `Identity:Bootstrap:HostOperators`. |
| `agent_token` | An agent's token (`principal_type` `agent`) never signs in through the person mapping. | Use the agent's own way in. |
| `no_subject` | The token has no issuer or no subject claim. | Check the provider's claims. |
| `groups_refused` | Assignments from groups are on and the groups claim is not an array of strings, the token has no `iat`, or it lives longer than allowed. | Check the provider's groups claim. |
| `identifier_too_long` | The issuer or the subject is longer than the module stores. | |
| `concurrent_conflict` | The first requests of one new person raced and the repeat lost too. A later request succeeds. | Nothing. |

Two things the code cannot tell apart: a host operator that is unknown and a token that simply has no tenant claim are both `no_tenant_claim_no_host_operator`; and a token whose address is missing or too long is `no_address`.

Other reasons for a `401` (an expired token, a wrong issuer or audience, a bad signature) happen before the identity module and are logged by the framework's authentication, not by this line.
