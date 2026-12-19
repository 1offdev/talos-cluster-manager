# Cluster security review

Sign in as the original administrator. Open **Deployment details → Security** on a completed, manager-created cluster. The page checks the cluster when opened and about once a minute while visible. Use **Refresh checks** after a change. **Needs review** filters the evidence, including intentional exceptions such as privileged infrastructure namespaces.

The manager uses its existing client configurations. It reads the Kubernetes API and inspects local client certificates. It never reads Kubernetes Secret resources for this review, changes security settings or stores scan output. Only counts, up to four example namespace names per finding, expiry dates and fixed guidance reach the page. The review does not log API server arguments, RBAC subjects or scanner messages.

| Check | What to verify |
| --- | --- |
| API audit logging | Each control plane should specify an audit policy and a log or webhook destination. Confirm that expected events arrive, that sensitive fields are excluded and that retention is appropriate. The TCM audit log covers a separate set of actions. |
| Secrets at rest | An encryption configuration flag cannot prove that the active provider encrypts Secrets or that existing data was migrated. Review provider order and migration records with the platform team. |
| Pod Security Admission | Counts use explicit namespace enforcement labels. Check exemptions and cluster defaults. Test stricter standards with warnings before enforcement. |
| Network policies | Counts cover namespaces with at least one Kubernetes NetworkPolicy. Test pod selectors and actual traffic in both directions. Flannel alone does not enforce policies. Cilium-specific policies are outside this count. |
| Role bindings | Review all cluster-admin bindings, including defaults, with the identity team. Custom roles, impersonation and namespace grants require separate review. |
| Certificate dates | The page checks TCM’s Talos and Kubernetes clients. Plan rotation under **Maintenance** within 30 days of expiry. Verify serving certificates and workload certificates separately. |
| CIS benchmark | When available, the latest dated Kubernetes CIS summary comes from Trivy Operator’s ClusterComplianceReport. TCM leaves compliance scans off by default. Reports older than 24 hours are marked stale. Check the benchmark version, manual checks and Talos applicability before drawing conclusions. |

The API checks expect the standard Talos API server pod label and container name. Missing, malformed, denied, timed-out and partial inventories cannot establish coverage. Each collection is limited to four pages of 250 items. Use **Independent verification** for copyable read-only commands against larger clusters. Review results privately.

**Security integrations** shows the installation history and latest health samples recorded by TCM. A healthy controller alone cannot establish policy enforcement or workload protection. Confirm externally installed components with their owning team. For Cosign image verification, use the trusted public key from your signing authority and the immutable image digest. Configure admission enforcement separately.
