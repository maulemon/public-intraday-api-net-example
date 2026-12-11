# Moved

The Binary API client (`NPS.ID.PublicApi.BinaryApiClient`, its tests, the fake servers and `deploy/azure`) now lives in
[BradyPLC/PowerDesk-POC-NP-Test-Tool](https://github.com/BradyPLC/PowerDesk-POC-NP-Test-Tool) as **PD.NpTestTool**
(PDDEV-11114, merge commit `794b492b235c9e90f0c1481bb78c1e80fbe2112b`, 2026-12-11).

- Old and new names: [docs/RENAMES.md](https://github.com/BradyPLC/PowerDesk-POC-NP-Test-Tool/blob/main/docs/RENAMES.md).
- Local clone: `D:\git\PowerDesk-POC-NP-Test-Tool`.

**This branch is frozen.** Make changes in the new repo. The STOMP reference client (`NPS.ID.PublicApi.Client`) stays
here; the session 5/6 runners in the new repo expect this repo as a sibling folder named
`public-intraday-api-net-example`.
