# Security

The mod runs a small HTTP server inside the game, so it is built to stay local:

- It listens on `127.0.0.1:8650` only and is not reachable from other machines.
- It refuses every request that carries an `Origin` header (sent by web pages) or names another host (DNS rebinding), so websites open in your browser cannot talk to it.
- It has no login. Any program already running on your PC can use it, the same as it could use the game.

If you find a way around this, or anything else that could hurt players, please report it privately through [GitHub's security advisories](https://github.com/MKI002/CS2-MCP-Stadtgeist/security/advisories/new) instead of opening a public issue.
