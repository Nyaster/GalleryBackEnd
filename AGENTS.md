# Working in GalleryBackEnd

Start with the [project map](PROJECT_MAP.md) to find the code and tests for a feature. Use the [endpoint chart](ENDPOINTS.md) to check its HTTP behavior.

## Agent workflow

1. **Orchestrate with Astra (`gpt-6.2-astra`).** Identify the outcome, dependencies and verification needed. Split independent work between agents. Give each agent a deliverable, the files or decisions it owns, and a way to check its result.
2. **Choose the worker model per assignment.** Default to `gpt-6.2-sol` for scoped implementation, source tracing, tests and documentation. Use `gpt-6.2-astra` when the assignment requires resolving ambiguous requirements, tracing a difficult concurrency bug or weighing changes across multiple contracts.
3. **Coordinate edits.** Run independent assignments in parallel. When one agent needs another's contract or result, settle that dependency first. Give shared files a single editor.
4. **Integrate and verify.** Each worker reports its changes, checks and open questions. Astra reviews the combined diff, resolves conflicts, verifies the result against the request and checks whether the project map or endpoint chart needs an update.

## Commit messages

When asked to commit, always use Conventional Commits. Write the subject as `type(scope): description` or `type: description` when a scope is unnecessary.

## Maintain the current implementation record

- When a change affects project structure, feature ownership, background work, or a critical implementation decision, update the affected entry in PROJECT_MAP.md in the same change. Give the source location and the consequence a future editor needs to preserve.
- When a route is added, removed, moved, or changes behavior, update ENDPOINTS.md in the same change. Check the HTTP method, composed route, access policy, handler behavior, and meaningful response differences. Include host-mapped endpoints and explicit HEAD actions.
- Edit or remove obsolete entries in place. These two documents track what is implemented and how it works today. Keep task plans, progress notes, and implementation history out of them.

## Tool usage

- Prefer dedicated reading, search, and editing tools. Use `rg` for text and `rg --files` or `fd` for file discovery.
- Start with narrow searches. Respect .gitignore and skip generated files, build output, and dependencies unless needed.
- Use `bat` or targeted reads for large files and `ast-grep` for structural searches when appropriate.
- Use `apply_patch` or a dedicated editor for focused changes. Prefer existing tools for simple operations and install tools only for a concrete need.
