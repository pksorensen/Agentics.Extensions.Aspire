# Changelog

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
