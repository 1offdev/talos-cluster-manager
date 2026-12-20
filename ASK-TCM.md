# Ask TCM

Open **Ask TCM** in the header after signing in. On a small screen, use the speech bubble. Type a question, select a suggested question or choose **Topics** to browse the built-in guide. Press **Enter** to submit and **Esc** to close the panel.

Try “How do I expand my cluster?” followed by “Can it happen automatically?” or “Where do I find it?” The assistant can use the current page, the deployment section and the previous topic. On the new cluster form, ask “Why is DRS disabled?” to include the current placement restriction when one is known.

## Recent questions

Ask “What questions have I asked so far?”, “What was my last question?” or “What did I ask about workers?” Select a question to jump to the original answer. **Back to recap** returns to that question in the list. Your draft stays intact and the question is never resubmitted.

The recap occupies one of the 12 exchanges kept for this sign-in. It lists matching questions from the previous 11 exchanges in order and skips other recaps. Links disappear when their answers leave the history. A recap leaves your last guide topic available for follow-ups. This lookup runs in memory without sending the transcript to Granite.

Ask TCM focuses on manager tasks. If it cannot connect a question to the guide, it explains its scope. Include the feature or task you’re working on, such as adding workers for a Python application. General programming help is outside the guide.

## Ask about the screen

- Choose **Explain item**, then click or tap a field, label, status, link or button. Ask TCM explains it without activating it or discarding your draft.
- Choose **Select & ask**, pick the item and type a specific question. For example, select **Worker RAM (GiB)** and ask “What if I change this to 12 GiB?” The answer uses the current plan, including named worker groups. The form stays unchanged.
- Pick a command heading or its text to learn what it does and how to interpret the result. **Copy** has its own explanation. The picker never reads or executes the command.
- In **Clusters**, the cluster name and layout share an explanation of the recorded node plan. Check **Health** for current scheduling restrictions.
- In **Machines**, select the IP or MAC in a **Network** cell. Ask “What are the IP and MAC here?” to see the last recorded pair for that VM. A missing address stays unknown. The column heading explains DHCP.
- While picking, use **Tab** or **Shift+Tab** to move between controls and headings, **Enter** to choose, or **Esc** to cancel. The picker times out after 50 seconds.
- The selection stays above the question box for follow-ups. Each question checks the item again, including supported unsaved edits. Use **×** to remove it. Selection is local to this tab. Pick again if the screen changes.

Any visible page item can be targeted. Coverage varies. Reviewed fields and actions have specific explanations. Other items suggest related topics or ask you to select a more specific field. A plan calculation describes the requested configuration, not measured utilization or admission by vCenter. Imported clusters omit the sizing snapshot.

The picker reads numeric, checkbox and date controls by type. It reads only the checked state of a checkbox. Other values require explicit approval in the component, including dropdown labels, cluster and folder names, versions and read-only metrics. Selected network fields can include the displayed node IPv4 and MAC addresses or a reserved VIP. It does not capture screenshots, arbitrary page text, unreviewed text inputs, credentials, confirmation text, logs, command output or configuration files. Selection answers use the built-in guide and calculations even when Granite is enabled. The resulting answers, including any displayed settings, share the same session history as other questions.

### Adding a field

Group related targets with `data-ask-group`. Mark a direct child with `data-ask-primary` when it alone supplies the reviewed value. Give independent actions their own nested group. Use a stable `data-ask-label` and a reviewed `data-ask-topic` or `data-ask-help`. Use `data-ask-value="setting"` only for non-sensitive single-line settings, `choice` for safe option captions and `display` on a single reviewed read-only value. Never mark a container of mixed data. Use `data-ask-private` to exclude a sensitive control or subtree. Keep help metadata itself free of credentials and personal information. Test selection with synthetic values and check that unapproved data never enters chat.

## Following an answer

Ask “How do I create my first cluster?” and choose **Open New cluster**. If vCenter setup is still pending, the answer points to **vCenter settings** first. The destination opens in the same tab. Chat history and your draft stay with you. Save any unfinished form before leaving it.

On a deployment, questions about tasks such as draining a node can open **Maintenance** when the selected cluster and your permissions allow it. Otherwise a link can take you to the cluster list to choose a deployment. Opening a destination never submits the form or confirms an operation.

Try “Who are you?”, “What does TCM stand for?” or “Which model are you using?” The assistant answers from product information and the current local AI setting. Greetings and introductions leave the last guide topic available for follow-ups.

## Optional local AI

As the administrator, open **Ask TCM → Local AI → Enable Granite**. This enables the feature for everyone who can sign in. Setup downloads IBM Granite 4.0 Nano 350M Q4_K_M (237 MB) and llama.cpp v1.2.0 (b13368) (18–25 MB), verifies SHA-256 hashes, then tests CPU inference. Reserve 450 MB of disk space and about 1 GiB of memory beyond TCM’s usual requirements.

The [stable release](https://github.com/ggml-org/llama.cpp/releases/tag/v1.2.0) specifies its [binary tag](https://github.com/ggml-org/llama.cpp/releases/download/v1.2.0/nightly-tag.txt). TCM pins that exact build and its checksums. If you enabled an earlier build, select **Enable Granite** again to install the approved runtime. The existing model file is verified and reused.

The model can refine a choice between guide entries supported by the original question and can emphasize relevant sentences in the answer. Read the full guide, especially before making changes. A small language model can miss context or reverse a recommendation. TCM displays reviewed guide text and keeps generated search queries private. It does not show free-form AI instructions.

- Linux x64 and ARM64 need a recent glibc, OpenSSL 3 and libgomp1. The Dockerfile includes the CPU dependency. Apple silicon uses the upstream macOS ARM64 build. Other platforms retain the built-in guide.
- First setup requires HTTPS access to GitHub, Hugging Face and their release download hosts. For disconnected installations, place the two exact files listed for your platform in [GraniteAssets.cs](Manager/Assistant/GraniteAssets.cs) in the manager data directory under `assistant/` before enabling. Keep their original filenames. The data directory must allow execution and be writable only by the manager. In Compose it is `/state/data`.
- Each model process runs offline, with no listening port. A single inference runs at a time with up to four CPU threads. Other simultaneous questions use the guide immediately. Each turn has a 15-second deadline. Clear chat to cancel a pending answer.
- **Disable Granite** stops future inference and retains the verified files. To reclaim disk space, disable it, stop TCM and remove only the `assistant/` subdirectory. Enabling it again rechecks both files. Questions never trigger downloads. The manager can run without these files.

## Scope and privacy

- TCM processes questions on the manager host using its existing Blazor connection. The browser needs access to the manager. The default guide needs no Internet access, external AI service, GPU, downloaded model or separate process. The optional model uses the same manager host.
- The guide is available to all signed-in accounts. Some tasks require additional permissions. Answers explain how to use TCM and identify the relevant screen. The assistant cannot execute commands, grant access or inspect arbitrary cluster state.
- The manager keeps up to 12 question and answer pairs and the latest draft in session memory. Browser tabs sharing that sign-in share the conversation and open state. The page used for suggestions is specific to each tab. Sign out or use **Clear chat** to discard the history. It does not survive a manager restart.
- Never include passwords, tokens, keys, configuration files or private logs. TCM blocks some common secret patterns but cannot identify every secret. The assistant does not log prompts, write conversations to SQLite or learn from operator input.
- When the suggested topic does not fit, try a specific term such as “resource pool” or “worker group”. Verify the actual deployment review before making changes.

## Updating the guide

The assistant also searches [field descriptions](Manager/Assistant/FieldGuide.cs) shared with TCM forms and [integration descriptions](Manager/Assistant/References.cs) drawn from the built-in installation catalog. For example, ask “What is Kyverno?” and then “Which version is it?” to see the catalog version. Check the cluster separately for installed versions.

The [topic catalog](Manager/Assistant/Knowledge.cs) contains the questions, answers, navigation hints, keywords and training examples. Keep IDs stable. When changing a feature, review its guide entry and cover the terms operators actually use. Add an independent phrasing to [the checks](Checks/AssistantChecks.cs) for important distinctions.

The C# engine builds a term index and trains a single-layer softmax classifier in memory from the bundled examples. It combines word and word-pair scores with term rarity and frequency, corrects unambiguous small typos, then selects reviewed text or offers alternatives. The weights are shared across sessions. Conversational data is separate.

Run the focused checks from the repository root with the pinned .NET SDK.

```sh
dotnet run --project Checks -c Release -- --assistant
```

The regular suite catches regressions in known scenarios. The focused command also runs a development diagnostic that excludes each example from training and retrieval once. It tests the ranker alone. We have used these examples to improve the vocabulary and ranking, so this diagnostic cannot independently measure accuracy.

For an independent review, freeze the build first. Have operators who did not write the guide supply new, sanitized questions without seeing the training phrases. Include ambiguous requests, unsupported topics and follow-ups. Judge whether the answer actually solves the task and whether it makes unsupported claims. Report direct answers, clarification requests, useful suggestions, wrong answers and appropriate abstentions separately. Once a question informs a fix, keep it for regression testing and use fresh questions for the next independent review.
