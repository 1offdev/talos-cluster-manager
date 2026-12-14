# Talos Cluster Manager

Follow the root engineering standards. This project uses per-page Interactive Server.
Keep the login and setup page static SSR and the dashboard interactive without prerendering.
Use the scoped ConsoleService for authorized operations and a fresh EF context per operation.
Keep deployment execution independent of the circuit and record intent before mutations.
Only use isolated test adapters under Checks or the loopback simulator under VmwareChecks for development.
