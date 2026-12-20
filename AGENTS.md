# Repository engineering standards

Build software that a human developer can understand, review, operate, and extend. Choose the simplest implementation that meets the actual requirements for correctness, security, usability, and maintainability.

These are reusable defaults. Apply the relevant sections to the work requested. Preserve established project decisions unless changing them is in scope; this file is not a request to migrate an existing application or build every capability listed below.

## 1. Working approach

- Inspect the repository, applicable instructions, current implementation, and available verification commands before making changes. Preserve unrelated work.
- Carry authorized work through implementation, relevant verification, and a clear handoff. Resolve routine, reversible choices independently. Ask when a material ambiguity, missing access, or consequential action outside the authorized scope blocks progress.
- Keep changes cohesive and reviewable. Avoid unrelated cleanup, speculative infrastructure, and framework migrations bundled into feature work.
- Use parallel work when responsibilities can be separated safely. Coordinate shared files and review the combined result.
- Report facts, assumptions, and blockers accurately. Never invent APIs, test results, screenshots, deployment outcomes, or tool availability.

## 2. Framework and authoritative sources

- For new applications that fit this stack, prefer C#, ASP.NET Core, and Blazor. Prefer Interactive Server when its connection and hosting model suits the application; select another rendering model for a concrete requirement.
- Prefer the newest stable, supported .NET generation. Do not select an older release solely because it carries an LTS label. Verify official support dates, deployment support, and dependency compatibility before selecting or upgrading versions.
- Keep SDK, runtime, ASP.NET Core, and EF Core versions compatible and reproducible. Respect existing version pins. Use previews only when the project explicitly chooses them.
- Use Microsoft Learn MCP and relevant installed .NET skills when available. Verify version-specific APIs and significant framework decisions against official documentation. If the tools are unavailable, use official documentation directly and state any material limitation.
- Discover available skills and tools by their actual names. Do not claim to have used an unavailable integration.
- Prefer framework facilities for dependency injection, configuration, logging, HTTP clients, background services, validation, authentication, and authorization.
- Where accounts are required, prefer ASP.NET Core Identity and supported native passkey capabilities. Keep essential application logic in C#; use JavaScript or other languages for a demonstrated need.

## 3. Feature organization and readable code

- Prefer a modular monolith organized into vertical slices: group code by feature or use case. Keep related UI, request handling, validation, business rules, and persistence easy to locate.
- Introduce project, module, service, or process boundaries for a real responsibility, security boundary, deployment need, or operational constraint. Do not create microservices by default.
- Use idiomatic C#, meaningful names, cohesive functions, explicit business rules, and straightforward control flow. A reviewer should be able to trace a user action to its persisted effect without navigating unnecessary layers.
- Extract abstractions when they clarify a responsibility, capture meaningful duplication, isolate an external boundary, or support a real variation. Do not create interfaces, factories, base classes, or extension frameworks for hypothetical future needs.
- Avoid both repetitive boilerplate and compressed code that obscures intent. Prefer local clarity over minimizing line count or maximizing reuse.
- Keep comments and documentation focused on intent, constraints, invariants, and surprising behavior. Do not narrate obvious code or produce documentation merely to increase its volume.
- Use asynchronous I/O, cancellation, bounded concurrency, appropriate resource lifetimes, and clear error handling. Keep retries bounded and safe for the operation; avoid retrying consequential mutations blindly.

## 4. Dependency discipline

- Prefer capabilities already provided by the chosen framework. Add a third-party dependency when it supplies a concrete benefit that outweighs its maintenance, security, licensing, and deployment cost.
- Check compatibility, maintenance, license, known vulnerabilities, and transitive dependencies before adopting a package.
- Do not add MediatR, AutoMapper, generic repositories over EF Core, custom mediator pipelines, or wrappers around standard APIs by habit. Use them only for a demonstrated need.
- Do not implement authentication protocols, cryptographic primitives, or other security-sensitive infrastructure merely to avoid a dependency.
- Keep frontend tooling proportionate. Do not introduce another JavaScript framework or component ecosystem without a clear requirement.

## 5. Product design and interaction

- Produce restrained, professional interfaces with clear hierarchy, deliberate spacing, readable typography, and purposeful color. Avoid neon glow, Matrix styling, gratuitous gradients, glass effects, and decorative motion.
- For enterprise consoles, use neutral surfaces, restrained accents for primary actions and selection, and consistent semantic color tokens. Pair status colors with text or icons. Use the project's branding consistently across navigation, sign-in, and documentation.
- Show the running application version in a consistent, accessible location such as the navigation footer or About panel. Use build metadata, preserve prerelease labels, and identify development builds with a short revision when available. Keep the installed version distinct from available updates. Verify the display in both local and packaged builds.
- Organize navigation around operator tasks. Give frequent actions a direct route and keep uncommon options under advanced settings. Avoid long stacks of collapsed panels. Keep navigation and availability consistent across pages and explain missing prerequisites.
- Teach unfamiliar terms where the operator makes a decision. For consequential operations, explain when to use them, what changes, the risks, and what to verify afterward. Make help available by keyboard and touch. Link issue counts to affected items, reasons, and next steps.
- In contextual help, expand unfamiliar acronyms on first use and explain what the item does before giving setup instructions. For a selected value, explain what it means in that record.
- Use the design skill from the ui.sh/Tailwind authors when available and relevant. Apply its design guidance without assuming its associated CSS framework or frontend stack must be adopted.
- Make dense screens readable through layout and progressive disclosure. Do not solve crowding only by shrinking text, padding, or controls.
- Support responsive layouts and appropriate appearance preferences, including light, dark, system theme, text size, and density where useful. Preserve contrast and keyboard usability in every supported mode.
- Keep useful page titles, actions, filters, and table headings visible during scrolling. Sticky regions need opaque backgrounds, correct stacking and offsets, and enough room for content on small screens.
- Show read-only values as read-only. Use explicit edit states with Save and Cancel when appropriate. Protect destructive actions with clear consequences and confirmation or a safe undo; require reauthentication when the risk warrants it.
- Provide meaningful loading, empty, error, success, pending, disconnected, and stale states. Prevent duplicate submissions. Never show success before the operation is confirmed.
- Distinguish what the application offers, what it recorded and what it can observe now. Say what a check verified. Reserve “supported” and “approved” for explicit commitments or decisions, and explain what an empty history means.
- Give controls accessible names, visible focus, usable hit areas, and predictable keyboard behavior. Dialogs must manage focus and cancellation correctly. Do not remove focus indicators to improve screenshots.
- Persist useful user preferences. Verify that the appearance selector and rendered theme stay in sync across links, filters, form submissions, browser history, and reloads. Resizable or movable panels must remain reachable, have usable minimum dimensions, and offer a reset.

## 6. Real-time behavior

- Prefer automatic updates for changing application state, progress, notifications, and connection health. Use Blazor's supported update mechanisms and SignalR or WebSockets where appropriate; avoid redundant transport layers.
- Push actual changes when the source supports them. Otherwise use bounded, cancellable polling with sensible intervals and backoff. Label the actual update mode honestly.
- Distinguish transport connectivity, source availability, data freshness, and delayed data. A connected socket alone does not establish that displayed information is current. Show relevant timestamps and stale or unavailable states.
- Reconnect safely and resynchronize with authoritative state. Handle duplicate, missed, and out-of-order events as the feature requires. Bound subscriptions, queues, and update frequency.
- Enforce authorization on subscriptions and updates. Never leak one user's data into another user's session or cache.
- Keep durable jobs and consequential operations independent of a browser tab or Blazor circuit. Persist important state and make progress and failures observable in the UI.

## 7. Configuration and operations

- Put application setup and routine administration in the UI whenever safely possible. Provide an initial setup flow when needed, with protected administrator provisioning and a clear completion state.
- Aim for a first run with safe defaults and minimal CLI or `.env` work. Let authorized operators configure providers, storage, backups, schedules, and notifications in the application where applicable. Identify the source of settings managed externally and explain how to change them.
- Let authorized operators configure integrations, validate settings, test connections, manage credentials, and inspect relevant health through understandable workflows.
- Validate changes before applying them. Show pending and saved state, apply changes without restarting when safe, and clearly identify changes that require a restart.
- Keep secrets out of source control, URLs, logs, exports, and ordinary configuration displays. Store them with supported protection mechanisms and respect administrative permissions.
- Use environment variables or configuration files for unavoidable infrastructure, bootstrap, and trust-boundary settings. Do not require routine file editing for settings the application can safely manage.
- For necessary out-of-band maintenance, provide a guided TUI when interaction helps and a scriptable CLI for automation. Reuse the underlying operation logic. Recovery paths must work when the web app or its database is unavailable.
- Grant only the privileges each component needs. Do not give the web application unrestricted host, container-engine, or cluster access to make administration convenient.
- Make relevant operational responsibilities visible: health, versions, backup and restore status, migrations, certificate or credential expiry, background failures, and retention. Add capabilities proportionate to the project's actual deployment.

### Sign-in and account management

- For applications with user accounts, consider passkeys and single sign-on. If the intended users or identity provider are unclear and the choice affects scope, ask the operator during planning. Respect existing identity infrastructure.
- Use OpenID Connect (OIDC) for federated sign-in and OAuth 2.0 for delegated API access. Where the application manages sign-in, let administrators configure and test the provider in the UI. Show the exact callback URL, required scopes, and provider-side steps. Protect client secrets and retain a tested recovery path before enforcing SSO.
- Let users register, name, review, and remove their own passkeys in account settings. Explain HTTPS and domain requirements and protect enrollment, removal, and account linking with appropriate identity verification.

## 8. Persistence and security

- Select SQLite or PostgreSQL from actual concurrency, deployment, durability, recovery, and operational requirements. Use SQLite when it is sufficient; use PostgreSQL when the workload needs it. Do not impose PostgreSQL on every project.
- Use EF Core where it fits. Keep transactions, constraints, indexing, migrations, and concurrency handling explicit. Do not build database portability layers for a hypothetical migration.
- Protect credentials and sensitive data according to the threat model. Use supported identity, authorization, password hashing, and key-management facilities. Enforce access control on the server and scope data access to the correct user or tenant.
- Keep required encryption keys recoverable and separate from the data they protect. Verify restores when backup or recovery behavior changes; a successful backup command alone is insufficient evidence of recovery.
- Validate untrusted inputs at boundaries. Use appropriate request, authentication, and webhook protections. Never use production secrets or personal data in fixtures or review artifacts.
- Define retention, export, and deletion behavior when the product stores user data, including the treatment of backups and any required retention exceptions.

## 9. Verification and review

- Use the repository's relevant build, format, analyzer, and test commands. Verify the changed behavior and consequential failure paths. Add regression tests for defects where they provide meaningful protection.
- Test at the appropriate boundary: unit tests for isolated rules, integration tests for persistence and external contracts, and browser tests for important user flows. Avoid tests that only restate trivial implementation details.
- For UI changes, inspect rendered screens and exercise interactions at relevant viewport sizes. Check scrolling, sticky elements, dialogs, cancellation, keyboard navigation, reconnect behavior, and error states as applicable. DOM presence alone does not establish usable design.
- Review dependencies and deployment changes for their actual risks. Use synthetic data and isolated environments where appropriate. Do not perform production mutations or destructive operations without authorization.
- Distinguish checks that passed, failed, were blocked, or were not run. Resolve relevant failures or document the blocker. Stop expanding verification once the remaining risk is adequately covered.

## 10. Handoff and project knowledge

- Explain what changed, why, how it was verified, and what still requires attention. Keep the response concise and useful to a human reviewer.
- For substantial work, save the important completion information in a readable report such as `FINAL-REPORT.md`; it must not exist only in terminal output.
- When a review ZIP is part of the workflow, include that report, relevant source or patches, validation evidence, useful screenshots, known limitations, exact operator steps, and revision identifiers. Include an inventory and checksums when required by the project. Exclude secrets, personal data, caches, irrelevant build output, and old review archives.
- Keep setup, build, test, run, deployment, and recovery instructions accurate as they change. Put detailed operational procedures in appropriate documentation rather than expanding this file indefinitely.
- Record significant project decisions briefly, with the constraint that motivated them. Do not add an architecture document or ceremony for every small change.

## 11. Operator instructions and copyable commands

- Separate numbered actions, runnable commands, expected results, and warnings. Identify the shell, working directory, prerequisites, and any values to replace. Keep flags, filenames, and sample values inline when they are part of a sentence.
- Give every runnable command or script in the UI a consistent code block with an accessible **Copy** button, confirmation, and a manual selection fallback. Preserve newlines and quoting. Copy only the command, excluding prompts, output, credentials, and generated tokens.
- In READMEs, guides, and GitHub release notes, use fenced code blocks with the appropriate language so the renderer provides its native copy control. This includes single-line Docker and Compose commands. Use plain, selectable code when the renderer lacks clipboard support.
- Group commands only when safe to run together. Separate destructive steps and actions that depend on a successful result. Test copied instructions in a clean environment, including multiline scripts and placeholder handling.

## 12. Quick install, containers, and release automation

- For deployable applications, establish the intended hosting model. If container support or publishing would be useful and the operator has not specified a preference, ask whether they want a Docker image, Docker Compose, and a GitHub Actions build and publication workflow. Keep these optional for projects that do not need them.
- Put a **Quick install** near the top of the README. State prerequisites, provide copyable steps, and show how to verify startup, open the application, and complete first-run setup. Distinguish fresh installation from upgrade and recovery.
- When container delivery is requested, provide a versioned image and a Compose example that can run without cloning the repository or building locally. Link directly to the required files, including a commented `.env.example` if needed. Explain persistent data and key storage, ports, health checks, and optional reverse proxy settings.
- For requested GitHub Actions publishing, test before publishing, use least-privilege permissions, and tie image tags to releases. Verify the published image on the supported architectures and check anonymous pulls for public images. Update quick-install references only after the image is available.
- Include copyable install and upgrade instructions in release notes. Preserve existing configuration and volumes during upgrades. Call out migrations, required operator actions, and rollback limitations. Confirm the documented download links and image tag work.

## Code Review Rules

- Flag broken authorization or user isolation, exposed secrets, unsafe migrations, unbounded work, and destructive actions without appropriate safeguards.
- Flag misleading live or success states, missing resynchronization after reconnect, and consequential operations coupled to a browser session.
- Flag unnecessary dependencies and abstractions when they materially obstruct understanding or maintenance. Prefer a concrete simplification over a stylistic rewrite.
- Require evidence for claims about correctness, usability, deployment, and recovery. Prioritize actionable defects and meaningful risks over cosmetic preferences.
