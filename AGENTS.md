# Working in GalleryBackEnd

Start with the [project map](PROJECT_MAP.md) to find the code and tests for a feature. Use the [endpoint chart](ENDPOINTS.md) to check its HTTP behavior.

## Maintain the current implementation record

- When a change affects project structure, feature ownership, background work, or a critical implementation decision, update the affected entry in PROJECT_MAP.md in the same change. Give the source location and the consequence a future editor needs to preserve.
- When a route is added, removed, moved, or changes behavior, update ENDPOINTS.md in the same change. Check the HTTP method, composed route, access policy, handler behavior, and meaningful response differences. Include host-mapped endpoints and explicit HEAD actions.
- Edit or remove obsolete entries in place. These two documents track what is implemented and how it works today. Keep task plans, progress notes, and implementation history out of them.

## Tool usage

- Prefer dedicated reading, search, and editing tools. Use `rg` for text and `rg --files` or `fd` for file discovery.
- Start with narrow searches. Respect .gitignore and skip generated files, build output, and dependencies unless needed.
- Use `bat` or targeted reads for large files and `ast-grep` for structural searches when appropriate.
- Use `apply_patch` or a dedicated editor for focused changes. Prefer existing tools for simple operations and install tools only for a concrete need.
