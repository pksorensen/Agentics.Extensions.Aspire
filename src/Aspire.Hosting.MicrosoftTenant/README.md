# Agentics.Extensions.Aspire.MicrosoftTenant

Models a local Microsoft tenant as an Aspire resource and supplies the OAuth
client-credentials endpoint shared by the Graph and ARM emulator packages.

```csharp
var tenant = builder.AddMicrosoftTenant(
    "kjeldager.com",
    "00000000-0000-0000-0000-000000000001")
    .AddAppRegistration(
        "azure-resource-api",
        "00000000-0000-0000-0000-000000000002",
        "local-only-secret");
```

This is a development emulator. It is not an Entra security test product.

Opening the tenant resource endpoint shows a built-in read-only portal for app registrations,
service principals, subscriptions, resource groups, custom roles, Communication Services and
dynamically provisioned ARM objects. It exposes metadata only; seeded client secrets and generated
credentials are never part of the portal state.

The portal understands Azure Portal-compatible hash routes such as
`#view/Microsoft_AAD_RegisteredApps/ApplicationMenuBlade/~/Overview/appId/{appId}`
and `#resource/{resourceId}/overview`. A consuming app can therefore use the
tenant endpoint as its local portal base URL without changing deep-link shapes.

Set `PersistData = true` to retain dynamically provisioned Graph applications,
service principals and ARM objects in the tenant resource's data volume across
AppHost sessions. Generated credential values are never persisted.

## Workload identities: an API, a managed identity, app roles

A service that calls an API with its managed identity in Azure can do the same
locally, with no change to its code:

```csharp
var tenant = builder.AddMicrosoftTenant("home.test", tenantId, o => o.HostPort = 18765)
    .AddApiRegistration("Skills API (local)", skillsApiClientId,
        "api://skills.test/skills-api", ["Organization.ReadWrite", "Marketplace.ReadWrite"]);

var homeIdentity = tenant.AddManagedIdentity("home", homeMiClientId, homeMiObjectId);
tenant.WithAppRoleAssignment(homeIdentity, skillsApiClientId, "Organization.ReadWrite")
      .WithAppRoleAssignment(homeIdentity, skillsApiClientId, "Marketplace.ReadWrite");

builder.AddProject<Projects.Api>("api").WithManagedIdentity(tenant, homeIdentity);
```

`WithManagedIdentity` sets `IDENTITY_ENDPOINT` and `IDENTITY_HEADER`, which is the App
Service and Container Apps managed-identity protocol. It also sets `AZURE_CLIENT_ID`,
`AZURE_TENANT_ID` and `AZURE_TOKEN_CREDENTIALS=ManagedIdentityCredential`. Both
`ManagedIdentityCredential` and `DefaultAzureCredential` (Azure.Identity 1.17) then get
tokens from the emulator's `/msi/token`. The plain-http endpoint is accepted.

The token has the shape Entra issues for an API that requests v2 tokens:

| Claim | Value |
|---|---|
| `iss` | `{public url}/{tenant}/v2.0` |
| `aud` | the API's client ID |
| `oid`, `sub` | the managed identity's object ID |
| `azp`, `appid` | the managed identity's client ID |
| `idtyp` | `app` |
| `tid` | the tenant ID, even over http |
| `roles` | the assigned app roles; left out when there are none |

It is signed with the same key as user tokens, so an API validates it against the
tenant's ordinary JWKS (`/{tenant}/discovery/v2.0/keys`).

`assignmentRequired` (the default) mirrors *Assignment required?* on the enterprise app.
A caller with no role on the API is refused with `AADSTS501051`, instead of being given a
token without roles.

A confidential app registration gets the same JWT through `client_credentials` with
`scope=<app id uri>/.default`. Any other scope, such as Graph, still gets the opaque
token the Graph and ARM emulators expect.

The identity header is generated per AppHost run. The client and object IDs are yours
to choose, so an API can trust the identity by object ID across runs.

## The sign-in page

The authorize endpoint shows a page laid out like Entra's *Pick an account* screen: a
white box on a light background, one row per seeded user (initials avatar, name, email,
job title), and *Use another account* for an address the directory has never seen when
`AllowUnknownUsers` is on. A user's directory roles are in the row's tooltip. There is no
Microsoft logo or wordmark on the page.

Three branding layers decide what surrounds it:

| Layer | What it shows |
|---|---|
| Default | The Agentics mark at the top of the box and an Agentics footer under it (`Agentics · Entra ID Emulator · {primary domain}`). |
| `.WithCompanyBranding(...)` | The tenant's own look: the logo replaces the mark in the box, and the accent colour, background colour or image and a sign-in line apply. The Agentics footer stays. |
| `.WithoutAgenticsBranding()` | No Agentics mark or wording anywhere in the HTML. What is left is a neutral box, with the company logo if one is set. |

```csharp
builder.AddMicrosoftTenant("contoso.test", tenantId, o => o.HostPort = 18765)
    .AddUser("anne@contoso.test", "Anne Holm", "Platform owner", ["Platform.Admin"])
    .WithCompanyBranding(branding =>
    {
        branding.Logo = "branding/logo.svg";          // relative to the AppHost directory
        branding.AccentColor = "#081632";             // button, links, avatar ring
        branding.BackgroundColor = "#f1f5f9";
        branding.BackgroundImage = "branding/bg.svg"; // optional, drawn to cover
        branding.SignInText = "Use your Contoso account";
    })
    .WithoutAgenticsBranding();                       // optional
```

On a dark `BackgroundColor` the footer under the box turns to light text. A background
image is expected to match its colour. An image over a light or unset colour gets the
footer on a light pill instead.

The logo and background are read when the AppHost model is built. A missing file fails
at startup. The files are inlined as data URIs and sent to the container in
`MICROSOFT_TENANT_BRANDING_JSON`, so the emulator needs no network access and no
mounted files. Linux limits one environment variable to 128 KB, so the inlined branding
is limited to 96 KB. An SVG logo is the comfortable choice. Colours must be hex values,
names or `rgb()`/`hsl()` calls.

The box always ends with **Emulated sign-in · no password** and, under it, *No MFA, no
consent — local development only*. This line marks the page as an emulator, so it
cannot be mistaken for, or passed off as, a real sign-in page. No setting removes it.

The markup that e2e suites drive does not change between modes:

- `data-testid="sign-in-as"` with `data-email` on each user row, and `sign-in-as-title`
  for the job title
- `sign-in-other`, `other-email`, `other-name`, `other-role` with `data-role`, and
  `sign-in-other-submit`
- `signin-error` for the error message

The forms have no `action` attribute, so they post back to the page's own address with
the query string included.

*Use another account* is collapsed for a person and opens on click. A browser under
automation (`navigator.webdriver`) gets it already open. That is how a suite can fill
`other-email` without clicking the row first.
