# Security

## Supported versions

Only the latest published version receives security fixes.

## Reporting a vulnerability

Do not immediately open a public issue if the problem allows command execution, unauthorized file access, or a network attack. First contact the maintainer through the private channel listed in the repository profile. If no private channel is available, open an issue containing only a general description and request a secure way to provide the details.

The HTTP engine must remain bound exclusively to `127.0.0.1`. Any change that exposes port 17394 to the network must be treated as security-sensitive.
