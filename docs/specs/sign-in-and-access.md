---
area: sign-in-and-access
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Server/Api/KeysEndpoints.cs
  - DraCode.KoboldLair.Server/Api/ProjectVisibility.cs
  - DraCode.KoboldLair.Server/Api/SettingsEndpoints.cs
  - DraCode.KoboldLair.Server/Auth/AuthEndpoints.cs
  - DraCode.KoboldLair.Server/Auth/DaemonAuthOptions.cs
  - DraCode.KoboldLair.Server/Auth/FederatedSessions.cs
  - DraCode.KoboldLair.Server/Auth/GitHubAuthEndpoints.cs
  - DraCode.KoboldLair.Server/Auth/GitHubFederationConfiguration.cs
  - DraCode.KoboldLair.Server/Auth/GitHubFederationService.cs
  - DraCode.KoboldLair.Server/Auth/JwtAuthenticationConfiguration.cs
  - DraCode.KoboldLair.Server/Auth/KoboldLairPermissionChecker.cs
  - DraCode.KoboldLair.Server/Auth/OAuthClientNames.cs
  - DraCode.KoboldLair.Server/Auth/OAuthServerConfiguration.cs
  - DraCode.KoboldLair.Server/Auth/OAuthStores.cs
  - DraCode.KoboldLair.Server/Auth/PublicAccess.cs
  - DraCode.KoboldLair.Server/Auth/ServiceAccounts.cs
  - DraCode.KoboldLair.Server/Auth/ServiceKeyRegistry.cs
  - DraCode.KoboldLair.Server/Auth/WebSocketCaller.cs
  - DraCode.KoboldLair/Data/Entities/ServiceKeyEntity.cs
  - DraCode.KoboldLair/Data/Entities/UserEntity.cs
  - DraCode.KoboldLair/Data/Repositories/IUserRepository.cs
  - DraCode.KoboldLair/Data/Repositories/Sql/SqlUserRepository.cs
  - DraCode.KoboldLair/Models/Users/User.cs
shaped-by: [FEATURE-019, FEATURE-026]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Sign-in and access

## Purpose

This capability decides who may use a KoboldLair server and what they may do there. People sign in with GitHub against an allowlist, scripts use API keys, and other clients can use the built-in OAuth server; all end up with the same kind of signed token, whose permissions every REST endpoint and WebSocket reads. It also keeps a server without sign-in from being exposed by accident, and limits which web origins may call it. The web client, the command-line agent and every owner-scoped screen depend on it.

## Requirements

### Requirement: Sign-in is off by default

The system SHALL run without sign-in unless `Authentication:Jwt:Enabled` is true. While it is off, the `/api/v1` resource routes and `/auth/refresh` and `/auth/logout` are not served, the WebSockets need no token, and a socket's caller is the local single user, treated as an admin without an identity. A server running as the local daemon asks for its own token instead.

#### Scenario: Local run with shipped settings

- **Given** a server on loopback with the shipped settings
- **When** a client opens `/dragon` without a token
- **Then** the connection is accepted, and its caller has admin rights and no subject

#### Scenario: Token required once sign-in is on

- **Given** `Authentication:Jwt:Enabled` is true and the loopback bypass is off
- **When** a client opens `/wyvern`, `/dragon` or `/kobold`, or calls an `/api/v1` route, without a valid token
- **Then** the server answers 401

### Requirement: Open server refuses to run beyond loopback

The system SHALL refuse to serve when sign-in is off and any bound address is not loopback, unless `KoboldLair:Network:AllowOpenAccess` is true. It answers requests with 503 and a text naming the settings, then stops with exit code 1. A server running as the local daemon is exempt from this guard.

#### Scenario: Bound to every interface without sign-in

- **Given** sign-in is off and the server listens on `http://0.0.0.0:57087`
- **When** the server has started
- **Then** it logs a critical message, stops, and its exit code is 1

#### Scenario: Deliberately open

- **Given** the same server with `KoboldLair:Network:AllowOpenAccess` true
- **When** it starts
- **Then** it runs, and logs a warning that anyone is let in

### Requirement: Signing secret is required outside Development

The system SHALL refuse to start when sign-in is on and no signing secret resolves, except in the Development environment, where it uses a built-in public secret and logs a warning. The shipped `Authentication:Jwt:Secret` reads the environment variable `KOBOLDLAIR_JWT_SECRET`.

#### Scenario: Production without a secret

- **Given** sign-in on, the Production environment, and `KOBOLDLAIR_JWT_SECRET` unset
- **When** the server starts
- **Then** startup fails with a message naming `Authentication:Jwt:Secret`

### Requirement: Short signing secret is refused

The system SHALL refuse to start with a signing secret shorter than 32 characters.

#### Scenario: Twelve-character secret

- **Given** `Authentication:Jwt:Secret` holds a value of 12 characters
- **When** the server starts
- **Then** startup fails with a message that the secret must be at least 32 characters

### Requirement: Dependent features require sign-in

The system SHALL refuse to start when `Authentication:OAuth:Enabled` or `Authentication:GitHub:Enabled` is true while `Authentication:Jwt:Enabled` is false. Both features are off by default.

#### Scenario: GitHub on, sign-in off

- **Given** `Authentication:GitHub:Enabled` true and `Authentication:Jwt:Enabled` false
- **When** the server starts
- **Then** startup fails with a message that GitHub sign-in requires `Authentication:Jwt:Enabled`

### Requirement: Token in the query string only where headers are impossible

The system SHALL accept a signed-in token in the `?token=` query parameter only on a WebSocket upgrade or a request that asks for `text/event-stream`, and only when the request has no `Authorization` header. Every other request must send it as a bearer header.

#### Scenario: WebSocket with a query token

- **Given** sign-in is on and a client holds a valid token
- **When** it opens `/dragon?token=<token>`
- **Then** the connection is accepted as that person

#### Scenario: Plain REST call with a query token

- **Given** sign-in is on
- **When** a client requests `/api/v1/keys?token=<token>` as ordinary JSON without an `Authorization` header
- **Then** the server answers 401

### Requirement: GitHub sign-in start

The system SHALL answer `GET /auth/github/login`, mapped only when GitHub sign-in is enabled, with a redirect to GitHub's authorization page. It sets a cookie `kl_github_signin` that is HttpOnly, SameSite Lax, limited to `/auth/github`, lasts five minutes, and is Secure when the request is https. The default scope is `read:user user:email`.

#### Scenario: Starting a sign-in

- **Given** GitHub sign-in is enabled and configured with a client id, secret and callback address
- **When** a browser opens `/auth/github/login`
- **Then** it gets the cookie and a redirect to `https://github.com/login/oauth/authorize` carrying a state value

### Requirement: GitHub callback is tied to the starting browser

The system SHALL accept a GitHub callback only with a state it issued within the last five minutes, not presented before, and from the browser holding that sign-in's cookie. States are kept in memory, so a sign-in under way does not survive a server restart.

#### Scenario: Callback link opened in another browser

- **Given** a sign-in started in browser A
- **When** browser B opens the callback address with A's state
- **Then** the server answers 400 with `invalid_state`, and that state cannot be used again

#### Scenario: Callback without a code

- **Given** a valid state and cookie
- **When** the callback carries no `code`
- **Then** the server answers 400 with `missing_code`

### Requirement: Failed GitHub code exchange

The system SHALL answer 400 with the error `code_exchange_failed` and a detail when GitHub refuses the callback's code or cannot be reached for the exchange.

#### Scenario: Expired code

- **Given** a callback with a valid state and a code GitHub no longer accepts
- **When** the server exchanges the code
- **Then** the answer is 400 `code_exchange_failed`, and no session is started

### Requirement: GitHub allowlist

The system SHALL let only GitHub accounts whose numeric id is on the allowlist sign in; an empty list admits nobody. The list is checked at sign-in.

#### Scenario: Account not on the list

- **Given** an allowlist without the account's id
- **When** that account completes GitHub's page and returns to the callback
- **Then** the server answers 403 with the error `forbidden`, issues no token and stores no user

### Requirement: Allowlist as one string

The system SHALL add the numeric ids in `Authentication:GitHub:AllowedGitHubIdsCsv`, separated by commas, semicolons or white space, to `Authentication:GitHub:AllowedGitHubIds`, and refuse to start when an entry is not a number.

#### Scenario: Two ids in one line

- **Given** `AllowedGitHubIdsCsv` is `101, 202`
- **When** accounts 101 and 202 sign in
- **Then** both are admitted

#### Scenario: A user name in the list

- **Given** `AllowedGitHubIdsCsv` is `101,octocat`
- **When** the server starts
- **Then** startup fails, naming the setting and `octocat`

### Requirement: Tokens handed to the web client

The system SHALL finish a successful GitHub sign-in with a redirect to the configured `Authentication:GitHub:PostLoginRedirectUri`, with `access_token`, `refresh_token` and `expires_at` in the URL fragment. The address is never taken from the request.

#### Scenario: Successful sign-in

- **Given** an allowed account and a post-login address `https://app.example/`
- **When** the callback succeeds
- **Then** the browser is redirected to `https://app.example/#access_token=...&refresh_token=...&expires_at=...`

### Requirement: User record kept at sign-in

The system SHALL keep one stored record per person under the subject `github:<numeric id>`, created at the first sign-in and refreshed with the current display name and email at each later one. The first creation time is kept.

#### Scenario: Renamed account signs in again

- **Given** account 101 signed in before and has since changed its display name
- **When** it signs in again
- **Then** the record `github:101` shows the new name with its original creation time

### Requirement: Email from GitHub

The system SHALL use the account's public email, and when there is none its primary email if GitHub reports it verified. A sign-in continues without an email when GitHub refuses the email request.

#### Scenario: App without the email scope

- **Given** an account with a private email and a GitHub app configured with the scope `read:user`
- **When** the person signs in and GitHub refuses the email request
- **Then** the sign-in succeeds with no email recorded

### Requirement: Roles and permissions

The system SHALL turn roles into permissions when a session starts. `admin` grants `manage_projects`, `execute_agents`, `view_all`, `view_own`, `manage_users` and `manage_config`; `user` grants `manage_projects`, `execute_agents` and `view_own`; `viewer` grants only `view_all`. Role names match in any case, and an unknown role grants nothing.

#### Scenario: Ordinary user

- **Given** a person signed in with the role `user`
- **When** they call `GET /api/v1/whoami`
- **Then** the answer lists their subject and exactly `manage_projects`, `execute_agents` and `view_own`

### Requirement: Default roles for GitHub sign-ins

The system SHALL give every person who signs in with GitHub the same roles: the built-in `user` role plus the roles in `Authentication:GitHub:DefaultRoles`. Configured roles are added to `user`; they do not replace it.

#### Scenario: Viewer configured

- **Given** `Authentication:GitHub:DefaultRoles` holds only `viewer`
- **When** an allowed account signs in
- **Then** its session has the roles `user` and `viewer`, and so may also manage projects and run agents

### Requirement: Permission checks read the token

The system SHALL decide endpoint permissions from the token's scope alone, without looking the user up. An authenticated caller lacking the required permission gets 403 with `Forbidden` and the permission's name; the wildcard permission `*` passes every check.

#### Scenario: User asks for provider settings

- **Given** a caller with the permissions of the role `user`, on a server where `/api/v1/providers` is enabled
- **When** they call it
- **Then** the server answers 403 naming `manage_config`

### Requirement: Own projects and all projects

The system SHALL show a caller only their own projects in listings that span projects. A caller with `view_all` or `*` gets every project when asking with `scope=all`; for anyone else that scope changes nothing.

#### Scenario: Admin without the scope

- **Given** an admin who owns two of the ten projects
- **When** they request a cross-project listing without `scope=all`
- **Then** only their two projects are covered

#### Scenario: Ordinary user with the scope

- **Given** a caller without `view_all`
- **When** they request the same listing with `scope=all`
- **Then** only their own projects are covered

### Requirement: Admin rights on WebSockets

The system SHALL identify a WebSocket caller by the token's subject, the same identity as on `/api/v1`, and treat a caller holding `view_all` or `*` as an admin on that connection.

#### Scenario: Role user on the Dragon socket

- **Given** a person signed in as `github:101` with the role `user`
- **When** they open `/dragon`
- **Then** the connection acts as `github:101` without admin rights

### Requirement: Token lifetimes

The system SHALL issue access tokens for `Authentication:OAuth:AccessTokenLifetimeSeconds` (default 3600) and refresh tokens for `Authentication:OAuth:RefreshTokenLifetimeSeconds` (default 1209600, 14 days). These settings apply to GitHub sessions too, even when the OAuth endpoints are off.

#### Scenario: Default GitHub session

- **Given** default settings with sign-in and GitHub on
- **When** a person signs in
- **Then** the access token expires one hour later and the refresh token after 14 days

### Requirement: Session renewal

The system SHALL answer `POST /auth/refresh` with a new access token and, by default, a new refresh token, keeping the session's subject, name, roles, email and permissions. An unknown, expired or used refresh token gets 401. Sessions are stored in the database and survive a restart.

#### Scenario: Refresh after a restart

- **Given** a signed-in person whose server was restarted
- **When** the client posts its refresh token to `/auth/refresh`
- **Then** it gets a new token pair, and the old refresh token no longer works

#### Scenario: Account removed from the allowlist

- **Given** a live session of an account that was since taken off the allowlist
- **When** the client refreshes
- **Then** the session is renewed with its original permissions, as the allowlist is not consulted

### Requirement: Reused refresh token ends all sessions

The system SHALL treat a refresh with an already used or logged-out token as a replay: it answers 401 and ends every sign-in session of that person. When two refreshes of one live token race, only one succeeds, and losing that race ends nothing.

#### Scenario: Replayed token

- **Given** a person signed in on two devices, one of which has already renewed its session
- **When** the replaced refresh token is presented again
- **Then** the answer is 401, and neither device can renew its session any more

### Requirement: Logout

The system SHALL answer `POST /auth/logout` with 200 and "Logged out", ending the session the given refresh token belongs to. An unknown or empty token gets the same answer. The access token already issued stays valid until it expires.

#### Scenario: Logging out

- **Given** a signed-in person
- **When** the client posts its refresh token to `/auth/logout`
- **Then** the answer is 200, and that refresh token gets 401 from `/auth/refresh`

#### Scenario: Unknown token

- **Given** a refresh token the server never issued
- **When** it is posted to `/auth/logout`
- **Then** the answer is still 200

### Requirement: Loopback bypass

The system SHALL let a request without a valid token run with every permission when sign-in is on, `Authentication:Daemon:LoopbackBypass` is true (default false) and every address the server bound is loopback. Any other bound address enforces the token. A server running as the local daemon ignores this setting.

#### Scenario: Bypass with a wildcard address

- **Given** the bypass on and the server bound to `0.0.0.0`
- **When** a request arrives without a token on an `/api/v1` route
- **Then** the server answers 401

#### Scenario: Bypass beside a trusted proxy

- **Given** the bypass on and an address in `KoboldLair:Network:TrustedProxies`
- **When** the server starts, not as a daemon
- **Then** startup fails, saying that one of the two must be turned off

### Requirement: Allowed web origins

The system SHALL allow cross-origin calls from any origin while sign-in is off. With it on, only the origins in `KoboldLair:Network:ClientOrigins` are allowed; with none set, the origin of GitHub's post-login address when GitHub sign-in is on; with neither, only loopback origins, with a startup warning.

#### Scenario: Configured client

- **Given** sign-in on and `ClientOrigins` set to `https://app.example`
- **When** a page from `https://other.example` calls the server
- **Then** the answer carries no permission for that origin, and the browser blocks the page from reading it

#### Scenario: Invalid entry

- **Given** sign-in on and `ClientOrigins` containing `app.example` without a scheme
- **When** the server starts
- **Then** startup fails, naming the entry

### Requirement: Trusted proxies

The system SHALL believe `X-Forwarded-For` and `X-Forwarded-Proto` only from the addresses or networks listed in `KoboldLair:Network:TrustedProxies` or `Birko:ForwardedHeaders`; with none listed, nobody is believed. An entry that is not an address or network stops startup.

#### Scenario: Behind a TLS proxy

- **Given** a listed proxy that forwards a sign-in start with `X-Forwarded-Proto: https`
- **When** the server answers `/auth/github/login`
- **Then** the sign-in cookie is marked Secure

#### Scenario: Unlisted sender

- **Given** no trusted proxy
- **When** a plain http request carries `X-Forwarded-Proto: https`
- **Then** the header is ignored and the cookie is not marked Secure

### Requirement: Creating an API key

The system SHALL let any caller with an identity create an API key with `POST /api/v1/keys`, available when the OAuth server is on, holding at least one of the permissions a key can carry. The 201 answer carries the client id and the secret; the secret is shown only then, as the server keeps only its hash.

#### Scenario: Key for a build runner

- **Given** a signed-in person with the role `user`
- **When** they create a key named `my-ci-runner`
- **Then** they get its `clientId` and `clientSecret`, and later listings show no secret

#### Scenario: Caller with only view_all

- **Given** a caller whose only permission is `view_all`
- **When** they create a key
- **Then** the server answers 400, as the key could do nothing

### Requirement: API key permissions

The system SHALL give a key only those of `view_own`, `manage_projects` and `execute_agents` that its creator holds at the time of creation.

#### Scenario: Admin creates a key

- **Given** an admin with every permission
- **When** they create a key
- **Then** the key has the three permissions and none of `view_all`, `manage_users` and `manage_config`

### Requirement: API key names

The system SHALL require a key name of 1 to 100 characters without white space or control characters, after trimming the ends. A name already used by any key or registered OAuth client, in any letter case, is refused with 409. When uniqueness cannot be checked, the answer is 503 and no key is created.

#### Scenario: Name taken in another case

- **Given** an existing key `CI`
- **When** anyone creates a key `ci`
- **Then** the server answers 409

#### Scenario: Name with a space

- **Given** a signed-in person
- **When** they create a key named `my runner`
- **Then** the server answers 400

### Requirement: Using an API key

The system SHALL exchange a key's id and secret at `POST /token` with the `client_credentials` grant for an access token acting as `service:<name>`. No refresh token is issued. The scope may be narrowed in the request; when it is left out, the token has all of the key's permissions.

#### Scenario: Script signs in

- **Given** a key named `my-ci-runner`
- **When** a script posts its credentials to `/token` with `grant_type=client_credentials`
- **Then** it gets an access token whose subject is `service:my-ci-runner`

### Requirement: Listing API keys

The system SHALL list the caller's own keys with `GET /api/v1/keys`, newest first, each with its client id, name, owner, permissions, creation time and whether it is disabled. A caller with `view_all` or `*` gets every owner's keys with `scope=all`.

#### Scenario: Ordinary user asks for all

- **Given** a caller without `view_all` who owns one key
- **When** they call `GET /api/v1/keys?scope=all`
- **Then** only their own key is listed

### Requirement: Revoking an API key

The system SHALL disable a key with `POST /api/v1/keys/{clientId}/revoke`, for its owner or a caller with `view_all` or `*`; for anyone else, and for an unknown key, the answer is 404. A revoked key stays listed as disabled and gets no new tokens, while a token it already obtained works until it expires.

#### Scenario: Someone else's key

- **Given** a key owned by another person
- **When** a caller without `view_all` revokes it
- **Then** the server answers 404 and the key keeps working

#### Scenario: Revoked key asks for a token

- **Given** a revoked key
- **When** its credentials are posted to `/token` in the form body
- **Then** the server answers 400 with `invalid_client`

### Requirement: Settings capabilities

The system SHALL tell any signed-in caller, at `GET /api/v1/settings/capabilities`, whether they may manage providers and budgets (`manage_config` or `*`) and whether provider management and API keys are enabled on the server, with a hint naming the setting to change when one is not.

#### Scenario: API keys switched off

- **Given** a server with sign-in on and the OAuth server off
- **When** a signed-in person asks for capabilities
- **Then** `keysEnabled` is false, and the hint names `Authentication:OAuth:Enabled`

### Requirement: Token endpoint answers

The system SHALL serve `POST /token` when `Authentication:OAuth:Enabled` is on, for form-encoded requests with client credentials in the body or HTTP Basic, but not both. Answers are marked `no-store`. A protocol error is 400 with an error code, except bad client credentials sent by HTTP Basic, which get 401 with a Basic challenge.

#### Scenario: Wrong secret by HTTP Basic

- **Given** a registered client
- **When** it calls `/token` by HTTP Basic with a wrong secret
- **Then** the answer is 401 `invalid_client` with a `WWW-Authenticate: Basic` header

#### Scenario: Both methods at once

- **Given** a registered client
- **When** it sends HTTP Basic credentials and a `client_secret` in the body
- **Then** the answer is 400 `invalid_request`

### Requirement: Device sign-in

The system SHALL let a client registered for the device grant obtain codes at `POST /device_authorization`, and give it tokens at `/token` for the person who approves the user code at `POST /device/approve` while signed in. Codes last 600 seconds by default. The token's scope is what the client asked for within its allowed scopes.

#### Scenario: Waiting for approval

- **Given** a fresh device code nobody has approved
- **When** the client polls `/token`
- **Then** the answer is 400 `authorization_pending`, and a second poll within 5 seconds gets `slow_down`

#### Scenario: Denied by the person

- **Given** a pending user code
- **When** a signed-in person posts it to `/device/approve` with `approved` false
- **Then** the client's next allowed poll gets `access_denied`

### Requirement: Authorization endpoint reports consent

The system SHALL answer `GET /authorize`, for a signed-in caller and a registered redirect address, with JSON that carries a code only when the person's consent for that client and scope is stored, and otherwise `requires_consent: true`. The server offers no endpoint that records consent. A public client must send a PKCE challenge by default.

#### Scenario: First request of a client

- **Given** a client registered for the authorization code grant and a signed-in person with no stored consent
- **When** a valid `/authorize` request is made
- **Then** the answer has `requires_consent` true and no code

#### Scenario: Unregistered redirect address

- **Given** the same client
- **When** the request names a redirect address it did not register
- **Then** the answer is 400 `invalid_request`, and the browser is not redirected

### Requirement: Client registration by admins

The system SHALL offer `POST /register` and `POST /register/{clientId}/disable` only when the OAuth server is on and `Authentication:OAuth:AllowDynamicRegistration` is true (default false), and only to callers with `manage_users`. The registering admin is recorded as the client's owner, so it appears among their API keys. If the owner cannot be recorded, the client is removed again.

#### Scenario: Admin registers a client

- **Given** dynamic registration on
- **When** an admin registers a client
- **Then** the answer is 201 with the client id, and the client is in that admin's `GET /api/v1/keys`

#### Scenario: Caller without the permission

- **Given** dynamic registration on
- **When** a caller with only the role `user` posts to `/register`
- **Then** the server answers 403 and creates nothing

### Requirement: Access data survives a restart

The system SHALL keep registered clients, API key owners, refresh tokens, authorization and device codes, consents and user records in the server's configured database, so keys and sessions keep working after a restart as long as the signing secret is unchanged.

#### Scenario: Key used after a restart

- **Given** a key created before the server was restarted
- **When** its credentials are posted to `/token`
- **Then** an access token is issued as before
