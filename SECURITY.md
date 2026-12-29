# Security policy

Playwarden lets an AI agent change a Unity project and, when the user allows it, run code in the editor. Please report vulnerabilities privately.

## Reporting

Open the **Security** tab of this repository and choose **Report a vulnerability**. Please do not open a public issue.

Include the version or commit, the Unity version, the operating system, and the steps to reproduce. Remove tokens and private data from logs:
files in `%LOCALAPPDATA%/Playwarden/instances` hold the token of an open editor, and `Library/Playwarden/journal.jsonl` holds arguments and results of commands.

This is a small project without guaranteed response times. Only the latest version gets fixes.

## What counts

Examples of a vulnerability:

- another program or a web page reaches the editor without the token;
- a tool runs although its access level is off, or while Emergency Stop is on;
- a tool changes files outside of the places it is allowed to.

Not a vulnerability, because it is documented behavior: an agent that has a shell, or that may write scripts (`ScriptWrite`) or run C# (`CodeExecution`),
can do anything the editor can. Access levels protect against mistakes, not against malice.
