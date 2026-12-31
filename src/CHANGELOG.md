# Changelog

## [0.8.2](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.8.1...v0.8.2) (2026-12-31)


### Bug Fixes

* **fordconnect:** refuse query strings the way Ford now does ([dbbe44f](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/dbbe44f4bb1c9600efa2219a78f7350b672ed4c6))

## [0.8.1](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.8.0...v0.8.1) (2026-12-21)


### Features

* **platform:** serve the Agent Setup Protocol from the emulator ([d49ee8f](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/d49ee8f17344066450e16ae19aa7c0666db5ee67))

## [0.8.0](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.7.3...v0.8.0) (2026-12-21)


### ⚠ BREAKING CHANGES

* Plans(...) presets, .Seat(...), per-plan .Project(...), WithPlanStorage and WithPlanTelemetry are replaced by one SeatPlan(seatPrice) per vendor plus platform-level WithStorage, WithTelemetry and WithProject(id, repository). The /plans/{id}/... lane paths are removed; the OTLP receiver moves to /otlp/v1/*. Fictional seats move to the vendor emulator (RunAsEmulator(e => e.WithSeat(...))). Client files are generated per vendor under .local/clients/. See docs/specs/seat-plans.md, "Changed in 0.8.0".

### Features

* seat plans share the platform base URL and discover seats from traffic ([140af77](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/140af77ac418fae56948fdba9690fb23fc546402))

## [0.7.3](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.7.2...v0.7.3) (2026-12-20)


### Features

* **anthropic:** emulate seat plans — OAuth seats, unified quota headers, per-seat metering ([d8af970](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/d8af9705137b09d5e7d58b3dcc3e2472e30dd666))
* **hosting:** Plans() for seat plans — vendor presets, generated client files, platform policy bundle, seat-plans sample ([ed0621a](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/ed0621a0a03cdc136a58619e8af88e6763f0e8ea))
* **openai:** emulate ChatGPT seat plans for Codex — signed seat JWTs, workspace discovery, quota headers ([86f8fa0](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/86f8fa08a139c0a6705b24dd3394260783b146db))
* **platform:** OTLP receive for plans — profiles, normalisation, repository attribution, compliance ([0253883](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/02538839cc04da6fbdbfbaf577816e5551b69185))
* **platform:** plan lane, plan ledger and usage-share allocation for vendor seat plans ([4fae21b](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/4fae21b862401f2ccc27ddc84b57fc5b936ebd6c))

## [0.7.2](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.7.1...v0.7.2) (2026-12-20)


### Bug Fixes

* **scaleway:** bind an emulator by its endpoint, so a platform in a container reaches it ([5dea9d6](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/5dea9d618916f7312e4adde4bf849e8181dff136))

## [0.7.1](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.7.0...v0.7.1) (2026-12-19)


### Features

* **fabric:** host Fabric apps and answer their semantic-model connector as the caller ([8fb36d2](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/8fb36d2e6a999c2ab4eda8ad0cce6f0b9e231d26))
* **fabric:** workspaces, role assignments, app items and model permissions through the API ([ed8e7ac](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/ed8e7ac8701c9d4cf81710ae06b676ece4263790))
* **scaleway:** a key per registration (IAM application, one shared group and policy) ([bd87272](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/bd87272e43b1151f88b8919659e07d3ac17d0cd9))
* **scaleway:** Scaleway Generative APIs hosting, emulator and platform provider ([6f1e92a](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/6f1e92a62428aad7677187d07fcf167d15f5d861))


### Bug Fixes

* **fabric:** serve hosted apps on an origin of their own, so an app's script never holds the portal session ([d75df5d](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/d75df5df942c211d83abe8ddc6eb0d6a12f4fde1))
* **scaleway:** honest geography, no pool retry on 423/429, served-model check ([b01be56](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/b01be56fefa91c6cb2e68e78f09ae0dff5cd6fb0))

## [0.7.0](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.6.0...v0.7.0) (2026-12-14)


### ⚠ BREAKING CHANGES

* **hosting:** (dd82f67) a model nothing pins is published, and answered in ai-platform-geography, as `unknown` rather than `global`; a Draft 2 `global` declaration is read as `unknown`.
* **emulator:** state.json written by this release holds the upstream credentials an upstream chose itself (NativeKeyState.Secret, PooledKeyRecord.Secret) sealed as `enc:v1:{kid}:…`, and releases up to 0.5.1 cannot read them. Before rolling back to 0.5.1 or earlier, start this release once with AIP_STATE_SEAL=off.
* **emulator:** since 9705c0a a token limit refuses a request while the reservations of requests in flight hold it (429 token_limit_exceeded, ai-platform-limit tokensPerMinute/tokensPerMonth, Retry-After: 1), before any token is consumed. Callers that fan out in parallel see 429s they did not see in 0.5.x; the reservation is now an estimate, not an upper bound.
* **emulator:** anthropic-beta is an allow-list since d4db746. An Anthropic upstream with no AllowBeta(...) values no longer relays every value; it uses the platform's list (WithAnthropicBetas, else the default above), and a value off it is 400 field_not_allowed before anything is sent.
* **emulator:** an anthropic-beta value off the allow-list is now refused with 400 field_not_allowed on /openai as well, where it used to be relayed.

### Features

* **emulator:** AIP_STATE_SEAL=off writes the state secrets in plain, for a rollback ([3263acc](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/3263acc6e91c44abf20977cac2ef0053a2329689))
* **emulator:** bound a token limit's overshoot by reserving each request's budget ([9705c0a](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/9705c0ad913293d50f69c9ba99483c15843e05cc))
* **emulator:** count requestsPerMinute and answer it as token_limit_exceeded ([fe64b96](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/fe64b96396998d992ac71065bf0c7562b5031045))
* **emulator:** send completeThrough and unmeteredRequests on /usage ([2f3b19d](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/2f3b19d57840ae01a8aad1df4f30734f75835029))


### Bug Fixes

* **emulator:** a resume never unblocks a pending registration's upstream keys ([8578783](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/857878318385862807c0832f8aac5150af3468b0))
* **emulator:** admit what Claude Code sends in the default anthropic-beta list ([6f92bdf](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/6f92bdf8c5aa909e915efad8253e254f310e2e16))
* **emulator:** an unmetered request reports no tokens on /usage ([c849aa7](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/c849aa79457cea961b54be977d24cef946c90085))
* **emulator:** count a request refused after the upstream answered it ([3fdbf4d](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/3fdbf4d6f89ec11bd9b0e772e237fbd2d6a84884))
* **emulator:** count a request whose caller goes away after it left ([89f7a9b](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/89f7a9b456dba4437bbce2a2b9f56eaf4e10d844))
* **emulator:** judge anthropic-beta on the OpenAI surface too ([a37b96e](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/a37b96e8b02cd14e2219581c01e99a9a78fb6f46))
* **emulator:** never relay a caller's anthropic-workspace-id or anthropic-user-profile-id ([4fc62e4](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/4fc62e4eafc5e4cb41ea17827e3f9a53199b20e2))
* **emulator:** read a generic upstream's 404 model_not_found and scrub its ids from relayed errors ([8dd8079](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/8dd80794a46c69ae3448f2e8cb45bfbf6d50ef0c))
* **emulator:** read an API Management refusal as a token limit only when it names tokens ([88a4afc](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/88a4afcd2f2aa99ed16071a7334b7d8f163fd4e6))
* **emulator:** reserve a request's estimated text, not its byte length ([8a13497](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/8a134979c65ef4e9020f765eb82b8aff15854216))
* **emulator:** scrub only id-shaped upstream identifiers, not error codes ([a105acf](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/a105acff68f96bc51173653c2d1ef14955e771a0))
* **emulator:** stretch AIP_STATE_KEY with PBKDF2 and take the key id from the stretched key ([050eeae](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/050eeae1b697fcec7a99773a78067785787a5268))


### Documentation

* **hosting:** what changed for a consumer of 0.5.1 ([11cff35](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/11cff35ecf8a6a84330bf608f02a43c41b4fb089))

## [0.6.0](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.5.1...v0.6.0) (2026-12-14)


### ⚠ BREAKING CHANGES

* **ai:** requests that carried a 1-hour cache TTL, hosted tools (web search, code execution, MCP, file search), stored files or stored responses inside nested members used to be forwarded and now get 400 field_not_allowed naming the member. Operators can allow a family per platform with requestFields.

### Features

* **apim:** enforce the request member rules in the gateway ([e6d7815](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/e6d7815988d99273349b0d58add91cb3f4d17466))
* **emulator:** rule nested request members by path, with array wildcards and typed tool lists ([ab17c3f](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/ab17c3ffdfb5c7d623385dae8f7749462d97a868))


### Bug Fixes

* **ai:** refuse nested members that change retention, price or data access ([122cbbf](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/122cbbf4a8eae80f46ce4ae03a17d0309ee712a3))
* **emulator,apim:** close nested request member gaps and admit only exact APIM paths ([d8473da](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/d8473dafe56b123bbed939fa65127da7d5326847))

## [0.5.1](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.5.0...v0.5.1) (2026-12-14)


### Features

* **vercel:** per-registration AI Gateway keys, emulated account API ([4c14510](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/4c14510e5f24afc5768acc66c7d3a843efad4fcb))

## [0.5.0](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.4.0...v0.5.0) (2026-12-14)


### ⚠ BREAKING CHANGES

* **ai:** requests carrying a Vercel providerOptions.gateway, models, provider or provider_options, or LiteLLM fallbacks, now get the platform's 400 instead of a 200 with the member removed; Responses requests carrying store:true, background:true, previous_response_id, conversation or prompt, and premium service_tier/speed values, are refused on every upstream.

### Bug Fixes

* **ai:** fail closed on unreadable bodies and cover every provider ([2ca6bde](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/2ca6bde2a8fd522552edce6a57084569e7d94615))
* **ai:** refuse compliance-affecting request members on both data planes ([704a194](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/704a19453abd0fe1175bce603507f98ce3a40412))
* **emulator:** align request-member checks with AI Platform Protocol Draft 3 ([5af89f3](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/5af89f3a473ca02afe83876fa0afa2124466f501))
* **emulator:** remove a parent and its stripped child as one deletion on the passthrough plane ([e6bb56a](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/e6bb56a2031ef262853748aa4b11e948221f125c))
* **emulator:** remove attribution members on the passthrough plane instead of refusing them ([abbe82d](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/abbe82d85a7fbc4dacdd8a03a4ab4f50ae05129b))

## [0.4.0](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.3.1...v0.4.0) (2026-12-14)


### Features

* **ai-emulator:** hetzner native keys — shared, pool and one token per registration ([eef10d7](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/eef10d75e279258adad2be9c2c83427d1592a049))
* **ai-emulator:** litellm native-key provider (virtual key per credential) ([3584847](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/358484721d2ffd87866651b57c9e8e4ccca06ed1))
* **ai-emulator:** native keys at OpenAI through the organisation Admin API ([75b5748](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/75b57481551eaf69aafeba23de01f6e445b8bdf2))
* **ai-emulator:** native-key seam and a passthrough data plane per upstream ([6cc3681](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/6cc36811f5b06424405612e30baca60b0bab611c))
* **ai-emulator:** native-key seam per upstream: picked keys, maintenance, error classes, key scrub; /embeddings ([86ce4d9](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/86ce4d9a81439af6dd38148b0f072e161c594b0d))
* **ai-emulator:** vercel ai gateway provider — shared/pool keys, caller cannot steer the gateway, routing and vck_ keys never reach the caller ([cb3cad2](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/cb3cad242a001fc9974c49552c3b05981fb023e8))
* **ai-hosting:** export the platform and its model sources to TypeScript and Go AppHosts ([b92527b](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/b92527bf05fe0c093d9db5572f490aa2d4beec8b))
* **ai-hosting:** RunAsEmulator(o =&gt; o.DataBoundary = [...]) sets the project policy's boundary ([2ea2c2a](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/2ea2c2a8399ec49cd86dbf65d61677faad698285))
* **ai-hosting:** WithDataBoundary(...) ([c0e153c](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/c0e153c2f71d3bd1da6b63fb0386f6703fbc4ae8))
* **ai-hosting:** WithFakeLlm, WithOpenAI, WithVercelAIGateway, WithScaleway, WithHetzner and WithOpenAICompatible ([f2c08d9](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/f2c08d9955da962a39cc2bd651e32f2a72ab8d59))
* **ai-kit:** data-plane conformance probe; thin-platform verbs in the AppHost namespace ([5b9aed4](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/5b9aed4ab6c721c53711f09c82f9a8c053e21007))
* **ai-platform-emulator:** several upstreams, routed per platform model, and the Anthropic surface ([ab03611](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/ab03611b74cf37e01d04a1f1f501aa4701012c06))
* **ai-platform:** azure-apim native-key provider and API Management policies for Foundry (design, not run) ([6548a77](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/6548a772597af348982065e17530125b95b7ea63))
* **ai:** the With* verbs build an implementation-neutral catalog; RunAsEmulator only translates it ([da5ff0a](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/da5ff0a9b0ece19922bd28ee28f3a7058c16fb65))
* **ai:** WithOpenAIOrganization takes an AddOpenAIOrganization resource, real or emulated ([b44284b](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/b44284b428e2c6720ed893cf04f7ea98e60755a8))
* **ai:** WithVercelAIGateway takes an AddVercelAIGateway resource ([cb04815](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/cb04815c91ec8585be37423271220fc98a5e6160))
* **anthropic:** Anthropic emulator and Agentics.Extensions.Aspire.Anthropic hosting package ([16da192](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/16da192c1decd075fb1eb0812783eab553f511c2))
* **aspire-ai:** VercelOptions.BudgetRetrySeconds/KeyRejectedSeconds; README says what the platform removes and that 402 is a 503 ([4c72a8d](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/4c72a8d866e4da2b3ad125c719be1b81aab2b782))
* **aspire-ai:** WithHetzner takes an AddHetzner resource, real or RunAsEmulator ([8e4cd26](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/8e4cd26396a4e3eb3e78f0e7e40c17aceac66124))
* **aspire-ai:** WithHetzner(key, h =&gt; …) with UpstreamKeys Shared, Pool(n), PerRegistration ([a292ea1](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/a292ea1efd98411092f87a76ec74ff2894326870))
* **azure:** PublishAsAzureApiManagement — deploy the platform with API Management as its origin ([eb99f4b](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/eb99f4b1f608fa1409ae3551f3713d47ad9e67b6))
* **emulator:** Anthropic provider with key pool, per-registration attribution and admin reconciliation ([268e723](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/268e723d3f1388f7d08a5d882111bff47fb3c361))
* **emulator:** delegate the tool catalog and /mcp to a tool catalog implementation ([9c184d4](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/9c184d4d7f81b929de13a2a93b565a951b68dd6c))
* **emulator:** OpenAI upstream-key toggle — shared, pool, registration, project ([db40659](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/db40659756d1db9674284ea8f66e4d6093a6da1e))
* **hetzner:** Hetzner Inference API emulator with AddHetzner hosting ([96a2756](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/96a2756a7380bfa554731f217c525f35cc4e64ef))
* **hosting-ai:** data-plane mode and native keys per upstream ([c280142](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/c280142993eb0071cf80058f22a95695e156cbfd))
* **hosting-ai:** LiteLLM behind the platform: AsLiteLlm, WithLiteLlm, WithLiteLlmCatalog ([fde7eef](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/fde7eef0a7bab8e8cba5145370795469988c615e))
* **hosting-ai:** WithAnthropic, a Messages-only upstream with one platform key ([f168820](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/f16882091f9b74f340c72b4f682c23555cfb3e92))
* **hosting-ai:** WithOpenAIProjects, OpenAI with a native key per credential ([1357658](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/1357658fc881270880d2e4fa525b3399e1f8dc93))
* **hosting:** AnthropicOptions.ReferencePrefix for the user profiles' reference_id ([6ef2ab2](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/6ef2ab2ef99f6f40fae6b8c543dafd0783563e37))
* **hosting:** WithAnthropic(key, a =&gt; …) with key pool, admin key and attribution ([ddc521f](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/ddc521f512abd03a22beeb297c68c4df6c7fb53a))
* **hosting:** WithToolCatalog wires a tool catalog implementation into the AI gateway ([1115959](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/1115959353e569202298d68a9479fab6c32cf0b8))
* **openai:** OpenAI organisation emulator and Aspire hosting package ([9d78774](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/9d787748e0feb8373a6a07aa63a7b0ffdb62c59b))
* **release:** pack and publish the Anthropic, OpenAI and Vercel AI Gateway packages and emulators; emulated samples ([99ffc33](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/99ffc332f80bd6bb3d962651fbf8ec1b7e6c5b91))
* **samples:** the Tangkraft sample puts a tool catalog behind its platform ([2bb0537](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/2bb053796885dca713ffa5c35e487007c831ea8c))
* **vercel:** Vercel AI Gateway hosting package and emulator ([499011b](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/499011bb402d70e98d64973613e5fb54d119c972))


### Bug Fixes

* **ai-emulator:** a key the upstream chose survives a re-scope ([e6d49b7](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/e6d49b7c18b47e0a990ba68234e49c440490ed52))
* **ai-emulator:** a provider can never fail a mint; key header and control headers belong to the provider ([05450ae](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/05450ae60eae2b47fc54da45c22eb02beb3e2568))
* **ai-emulator:** an upstream cap that is no registration's own answers 503, for every provider ([a678e5e](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/a678e5e71eb2a650731c70c7949f0ff439591853))
* **ai-emulator:** Hetzner and LiteLLM scrub any key of their shape, like the other providers ([cf3a93c](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/cf3a93cde7de9b9479098a4784d5464bc68b97f2))
* **ai-emulator:** hetzner keys survive a flipped toggle, an empty pool and a bad catalogue without burning the API budget ([10d3a26](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/10d3a26a18fdea88b72618f70b4abb63a12b1bfa))
* **ai-emulator:** no caller steers any upstream's model by header, nor LiteLLM by client fallbacks ([9bae6bc](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/9bae6bccefdf5cb06fa68085edcb4d8f5d7f8ff7))
* **ai-emulator:** upstream refusals carry Retry-After, a model-not-served class and a scrubbed model id ([2dac266](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/2dac2668b1dfa0011e4eb8d53de4da2355fa8e81))
* **ai-emulator:** vercel — callers cannot pick the model by header or top-level fallback; no gateway headers, billing or gen_ ids in answers; 402 is a 503, not a registration limit ([de28971](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/de289711b89f163309d5a017af5c79fab12b8709))
* **ai-emulator:** vercel — the served-model check reads routing.originalModelId only; canonicalSlug may differ for an alias id ([20d9297](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/20d92973a5656b9cf93b12688012b0fa5a1be1f3))
* **anthropic-emulator:** the compatibility endpoint sends the six x-ratelimit-* headers ([641fb14](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/641fb144c36f348ffe80bb161059631bca2d12d9))
* **apim:** fixes from the first live run against API Management Basic v2 ([97e5175](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/97e5175056fac4e083ae4866d3b3ce71752c3c63))
* **aspire-ai:** hetzner label keys checked at build; sample refuses an unknown key mode; docs on mode flips ([08dd133](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/08dd13393dce625e07f1eade27caaff7a56e6b40))
* **aspire-ai:** restamp the Hetzner upstream in the neutral catalog before start ([3182ab2](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/3182ab2c67cd71924a913f535244b74ed71d2806))
* **azure:** bearer step warns instead of failing the deploy; one non-admin sign-in user by default; refuse brokered sign-in in publish ([3844a72](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/3844a72d0014d21b955f2ce31d20cc9a69d47455))
* **emulator:** Anthropic attribution repair only on the exact id sent; deadline-owned profile creates; no suspend in shared mode; betas refused, never edited ([89d32fd](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/89d32fd767353685fe5ea67ac30d892611d27892))
* **emulator:** keep the compatibility endpoint's x-request-id and x-ratelimit-* behind ([6cc6794](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/6cc67948ba74ed151866448f01bb1685d2501d38))
* **emulator:** OpenAI mode flips strand nothing; archived platform project; legacy revoke ([994ef05](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/994ef051102eac3eda1b9a0f7751c8866e78e655))
* **emulator:** OpenAI settings without upstreamKeys keep meaning project mode ([cad7e09](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/cad7e09423149f59bd96ab88fcc9cc589d101992))
* **hetzner:** VAT defaults to 0 as measured; measured cost_cap error text ([b32b283](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/b32b283d64c09a13922fbeb6307921138d2c6b0f))
* **hosting:** OpenAI usdPerMillionTokens keeps every digit, so a tiny price is not written as 0 ([8b0cc04](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/8b0cc04d478fe557f31624cb1cb5bc4ccc58a52d))
* **hosting:** RequireAttribution without Attribution fails at build; warn about global models outside the data boundary ([c51d9a0](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/c51d9a0336273404a3056a57253e25133b4348fc))
* **litellm:** one enforcer for the token limit, and wildcard deployments are not a catalogue ([1937e24](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/1937e24df406aca09e38ce86308b80495c8d3e8e))
* **platform:** a caller's body user_profile_id is the platform's 400 on both data planes ([5ae7d68](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/5ae7d68d730549257a7ed33690aa5f6fa98c7f5a))
* **platform:** key the git provisioning lock per project ([ea902e7](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/ea902e78e4bbe33f527c60e99c1abfec39c36042))
* **platform:** one git provisioning at a time ([a4f8136](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/a4f8136f9b625838557094c21a0ba1d116dd0433))
* **platform:** one OpenAI platform project when its creators race ([bc95253](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/bc952531bd0f817d18349b9af81b088e23609bcd))
* **release:** pack and publish Agentics.Extensions.Aspire.AI.Azure ([9134a11](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/9134a114379609bb3f6b867c7e1e61e12bab3867))
* **vercel:** a chat request without messages is 400 param "messages", ahead of the rate limit ([ef69ca3](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/ef69ca317751cad7c7e7d6df72b06a5c4cd536f0))
* **vercel:** measured error shapes and only the declared keys are seeded ([3273ebc](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/3273ebccf4217e04216f3852b55e4973008dd15b))


### Miscellaneous Chores

* **release:** release 0.4.0 — four AI upstreams with emulators ([70ee866](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/70ee86619799e47f5eb8ebb09bc679c56740eeed))

## [0.3.1](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.3.0...v0.3.1) (2026-12-12)


### Features

* **fabric-emulator:** Power BI and Fabric REST, a DAX engine and MCP over in-memory models ([006839e](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/006839e0929b884c69953725845240bb42852ccb))
* **fabric:** hosting — AddFabric, workspaces, semantic models, RunAsEmulator and WithReference ([2f040ab](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/2f040ab9ab13ea82a624caf7a61f963e5eebb7eb))
* **fabric:** MCP auth discovery, release plumbing, spec and READMEs ([2c731aa](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/2c731aa308689d3fb47dceeeaba481fb5d6bfe7a))
* **fabric:** the emulator's portal and the Tangkraft sample ([0c5fdf8](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/0c5fdf8a61d65c8f40d0738ba956478e6d4dd2da))
* **git:** the default emulator image is registry.agentics.dk/agentics/pks-agent-git, public pull ([91ed0e0](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/91ed0e034111c4958605df583538b6eedb70c0c3))
* **git:** the emulator pulls the published pks-agent-git image, behind the AGXGIT001 acceptance ([d985ae2](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/d985ae239f049a5d8dfa1b0f7487a82f8b3e5e70))
* **microsoft-tenant:** let an API registration take its application ID URI as audience ([fb6e4de](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/fb6e4de2c18cb2c9262b7292cc2772eff850cfab))


### Bug Fixes

* **fabric-emulator:** refuse impersonatedUserName, name row-level security roles as not applied ([1c0418f](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/1c0418f042fa8498330fe4087d69bdc412a693af))
* **fabric-emulator:** refuse what it cannot evaluate, compute calculated columns, test real tenant tokens ([9cbc6e4](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/9cbc6e48cdc67679c00ba22c828a5c4f52667319))
* **fabric:** let the containerised emulator reach the tenant ([47b077f](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/47b077f93a0e9dbc8fb75268aac4cdafc21a9bbf))

## [0.3.0](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.2.15...v0.3.0) (2026-12-08)


### ⚠ BREAKING CHANGES

* the packages now require Aspire.Hosting 17.0.1. An AppHost still on Aspire 13.x stays on 0.2.x. A 13.x AppHost that project-references this repository's source is lifted to Aspire.Hosting 17 on its next build; upgrade that AppHost to 17 first.

### Features

* **ai-emulator:** provider-aware git — GitHub repos through its API, no proxy ([fb3f9fc](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/fb3f9fc4afb0dbc801434e913f6ed4266cc8e106))
* **ai-platform:** ai-platform/1 emulator (discovery, identity source, control plane, data plane) ([78a7579](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/78a75793e9ff57fed74c7c6ea413088e4e537a18))
* **ai:** add Aspire.Hosting.AI, an ai-platform/1 gateway and WithAIPlatform ([aa4bf6c](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/aa4bf6c107ede90ada0f7731dcfedbe9dde15863))
* **ai:** brokered sign-in at the Microsoft tenant emulator (WithSignIn) ([7558fc3](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/7558fc3cea2354f4905cd0c917326b0a623692f6))
* **ai:** DEMO to PROD pipeline per project behind the platform ([09d129f](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/09d129fca58d31fd7ba9a30f5f962b6767737bf0))
* **ai:** hosting verbs for departments, profiles, catalogue, data products and seeded usage ([f6b7041](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/f6b70419665c7e9c0fb5968f146cbdd2dd1f3e1c))
* **ai:** one git repo per project behind the platform ([1179c8f](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/1179c8f2034bad2ec23a2907663d9d031460b419))
* **ai:** portal MCP server behind the platform key at /x/agentics/mcp ([cab2a19](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/cab2a19d34e5e37fda21ad2eb6c11b6b1941fb62))
* **ai:** the platform's own pages wear the sign-in tenant's branding and a page note ([55f6f40](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/55f6f40971d8a7a43104f3dfe47a89e0e8d33309))
* **ai:** WithMcp card theme and the Foundry upstream reads git with R ([fc92e6d](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/fc92e6dc87c1fa3d58764d868364ac3c9bb31aa2))
* **azure-resource-manager:** pass the query string to ARM providers ([ebda877](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/ebda87766fd7c914b52f004ffb5f045d4f0abdd0))
* build the hosting extensions against Aspire 17.0.1 ([f326623](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/f326623f3e4c53a6c79561f828d9b22ef550961d))
* **emulator:** agentics domain extensions — attributes, members, directory, catalogue, data snapshots, access requests, activity, extended usage and limits ([564c6c5](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/564c6c58314424909a794c8c40172c0f2d72eb80))
* **foundry:** a read-only web view of the emulator on GET / ([3541a6c](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/3541a6c6e22544e6a719da0564bb1a92b3a405e9))
* **foundry:** a scenario's picker words replace the Danish defaults ([f4f1e46](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/f4f1e46bd343c429559afd485b5e6ed123031f3a))
* **foundry:** Foundry emulator and Aspire.Hosting.Foundry ([a09c33b](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/a09c33bd7b6b1918ce374a64a181ff9cad320033))
* **git:** AddGitHost — GitHub/Azure DevOps for deploy, RunAsEmulator for local ([6e7a7d6](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/6e7a7d628f7ad3743ca22fe39191d6b7739bc0b5))
* **microsoft-tenant:** Entra-style "Pick an account" sign-in page with branding layers ([beb19b7](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/beb19b72b12e4443c9917438231771962de41004))
* **teams-bot:** RunAsEmulator — a local Teams emulator for AddTeamsBot ([08347d4](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/08347d41fd11f13f3542ec47c4c754b5d9665d0d))


### Bug Fixes

* **ai:** a platform in a container reaches the sign-in tenant by its container address ([25ae9ca](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/25ae9ca6fee09db1df6d1136ef18ba61c7f6a61d))
* **ai:** activity.jsonl is written without a byte order mark ([81c0ed1](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/81c0ed1c29fcaab1669001c1ab596b84c934e7f4))
* **ai:** approving a project without a repo is 409 nothing_to_approve ([df948c5](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/df948c56467c57d0d9c3cacd87b8ae235890820e))
* **ai:** close the review findings on the platform emulator, hosting and sample ([d5962c5](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/d5962c535a7cfcaf0625f2c4b713319e8f33fe41))
* **ai:** copy data-product snapshots only in run mode; test seed data grants ([04c6b7a](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/04c6b7a0e28f2b82020f9219f581750fec5b9bed))
* **ai:** let retry-login recover a denied registration, and show the gateway's URLs ([87b4546](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/87b45467b33e6599e2f2de3c9928d042f8df322d))
* **foundry:** the emulator image carries git, so show_pipeline works in a container ([1c40016](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/1c40016f551ba0e05a1ae67d7e767209005a6e46))
* **foundry:** web view says 'bearer token', and code wraps at word boundaries ([d11e1d8](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/d11e1d8ace4ef0efd5b9922ec923dfe954bad7b7))
* **git:** RunAsEmulator drops the generated provider credential from the run model ([002bd24](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/002bd24f23716d4e1f876c95123b4c2606305eb2))
* **tenant:** a long account list scrolls inside the sign-in box ([5963424](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/5963424f926842438327d8dcb4491aac1fd76ecc))

## [0.2.15](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.2.14...v0.2.15) (2026-11-25)


### Features

* **teams-bot:** WithName — name the Teams app outright ([#26](https://github.com/pksorensen/Agentics.Extensions.Aspire/issues/26)) ([5c3d00a](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/5c3d00a90b0497c12e89da208719834fc7529510))

## [0.2.14](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.2.13...v0.2.14) (2026-11-24)


### Bug Fixes

* **microsoft-tenant:** the emulator image tag follows the package version ([#24](https://github.com/pksorensen/Agentics.Extensions.Aspire/issues/24)) ([9bb25c2](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/9bb25c2451a909f84f4128eec3aed48aaa6d0d8c))

## [0.2.13](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.2.12...v0.2.13) (2026-11-24)


### Features

* **microsoft-tenant:** managed identities and app-role tokens for API registrations ([#22](https://github.com/pksorensen/Agentics.Extensions.Aspire/issues/22)) ([d624f3a](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/d624f3a0cae066eb59e31affd9498bac7cb0029a))

## [0.2.12](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.2.11...v0.2.12) (2026-11-17)


### Features

* **emulators:** Bot Service provider and federated credentials ([#19](https://github.com/pksorensen/Agentics.Extensions.Aspire/issues/19)) ([863c62b](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/863c62b3b74603ddf0a60572bb7488be62bc671a))

## [0.2.11](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.2.10...v0.2.11) (2026-11-17)


### Bug Fixes

* **teams-bot:** private and shared channels ([#17](https://github.com/pksorensen/Agentics.Extensions.Aspire/issues/17)) ([1b1a677](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/1b1a677f40ba97507efc1c0d15ef873e31f89a98))

## [0.2.10](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.2.9...v0.2.10) (2026-11-17)


### Features

* **teams-bot:** group chats and channels, and the manifest handed to the app ([#15](https://github.com/pksorensen/Agentics.Extensions.Aspire/issues/15)) ([b66bb51](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/b66bb5168ada9b6f5f83f2c49d9d7d6f99dfbe40))

## [0.2.9](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.2.8...v0.2.9) (2026-11-16)


### Features

* **teams-bot:** command menu from teams-app.json commands ([c3db47a](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/c3db47a58d91b6d4c75bcf1effaaf8ff48c18bdf))

## [0.2.8](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.2.7...v0.2.8) (2026-11-16)


### Features

* **teams-bot:** conversational bots and WithMessagingEndpoint ([5f2915c](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/5f2915cd73dd3f441dc8cd9b66b1563f53d918c3))

## [0.2.7](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.2.6...v0.2.7) (2026-11-15)


### Features

* bridge local Azure user access ([29112e9](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/29112e9b786fce646ddd4354d3fdd6dfdc9a0c00))
* improve Next.js development diagnostics ([cc7b30d](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/cc7b30d2dd5931d2a9ee4bc3c5012322c8519539))
* **teams-bot:** Teams notification bot with the app package as a deploy artifact ([a54868f](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/a54868fa6c4e1245e15e287d8c8bd455da46c6d4))

## [0.2.6](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.2.5...v0.2.6) (2026-09-03)


### Features

* **stripe,userdata,registry:** udgiv de tre sidste udvidelser som pakker ([432510f](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/432510fe92533429b66dad017c428225f03511fe))

## [0.2.5](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.2.4...v0.2.5) (2026-08-29)


### Features

* **declare:** AddAgenticsDeclare as a package, so the AppHost half stops being a copy ([4d63926](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/4d63926dcf2fc8c0a335a3f9ac26edc454aa6c22))
* **mitid:** godkend MitID-testlogin fra en test — uden telefon ([33245a4](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/33245a4102f863994698bed31bc0f6a5d42b7727))

## [0.2.4](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.2.3...v0.2.4) (2026-08-20)


### Features

* **fordconnect:** emulate FordConnect 2.0, and replay a recorded car ([dd625eb](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/dd625eb217334b86bc0bd5e428f5f7dec1312c2c))
* **microsoft-tenant:** interactive sign-in for the emulated tenant ([b6703a6](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/b6703a6bae33ec1b003659d4c690798c619f9913))

## [0.2.3](https://github.com/pksorensen/Agentics.Extensions.Aspire/compare/v0.2.2...v0.2.3) (2026-08-03)


### Features

* add local Microsoft cloud emulators ([5ddc8ae](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/5ddc8aeeb9bd9b1a61503a10c0ba6b6bd8c57ae3))

## 0.1.0 (2026-07-24)


### Features

* initial 0.1.0 release ([0fd6186](https://github.com/pksorensen/Agentics.Extensions.Aspire/commit/0fd6186c83e9db81e364f570a5c519dc5a9d47cc))
