## What and why


## Database
- [ ] No SQL changes, **or** the new script under `Hermes/SQL/` is listed here and is guarded and re-runnable.

## Tests
- [ ] `dotnet test` passes. The pipeline runs it.
- [ ] **If this touches the User Guide, Admin, Metrics, the header tabs, `MainLayout` or authorization:** the Playwright suite passes locally. The pipeline does **not** run it.
  ```powershell
  npm --prefix .\Hermes.FrontendTestHost run test:frontend:playwright
  ```
  Paste the summary line, e.g. `21 passed (1.0m)`:
