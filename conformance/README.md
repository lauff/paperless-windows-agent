# Protocol conformance fixtures

Language-neutral descriptions of how an agent answers the server, for protocol version 1
([WINDOWS_AGENT_PROTOCOL.md](https://github.com/lauff/paperless-ngx/blob/dev/_fork/WINDOWS_AGENT_PROTOCOL.md)).
Each file in [`v1/`](v1/) is one scenario: a share with files, then steps in which the server
sends a request and the agent's answer is matched against a pattern.

- **This repository** replays every fixture against the real agent engine, with the mock
  server playing Paperless (`tests/Agent.Tests/Conformance`). A change in the agent that breaks
  a fixture fails CI.
- **The server** (lauff/paperless-ngx, simulated agent in issue #84) can use the same files:
  the patterns say what a conforming agent sends, so the simulated agent can be checked
  against them, and the server's own end-to-end tests can drive the same scenarios.

A protocol change updates the fixtures in both repositories together; an incompatible change
goes into a new `v2/` folder.

## File format

```json
{
  "description": "What the scenario shows.",
  "share": { "files": { "/a.pdf": "content" }, "mode": "read_only" },
  "hello": { "type": "hello", "body": { "features": { "$contains": ["upload"] } } },
  "steps": [
    {
      "name": "optional label",
      "send": { "type": "list", "body": { "share_id": "${share}", "page_size": 2 } },
      "expect": { "type": "list_result", "body": { "items": { "$length": 2 } } },
      "capture": { "page": "body.page_token" }
    }
  ]
}
```

| Key | Meaning |
|---|---|
| `share.files` | Files in the share before the agent starts (path relative to the share root → UTF-8 content). After the run every file that is still in its place must have this content, unless a step wrote to it. |
| `share.mode` | Mode the user selected (`read_only`, `upload_only`, `move_rename`, `move_rename_delete`); without it the folder is new and Read Only. |
| `share.trash_folder` | `true`: the user has switched on a trash folder, outside of the share. |
| `hello` | Pattern for the agent's `hello` envelope. |

A step runs its actions in this order:

| Key | Action |
|---|---|
| `wait_for_hashes` | `true`: wait until the agent has hashed every file. |
| `write` | `{ "path", "content" }`: the user creates or changes a file in the share. |
| `delete` | Path: the user deletes a file. |
| `set_mode` | The user selects another mode (the agent sends `shares_changed`). |
| `send` | `{ "type", "body" }`: the server sends a request; the actual value is the reply envelope (`v`, `type`, `id`, `reply_to`, `body`). |
| `download` | `{ "path", "range"?, "file_id"? }`: a `download` with normal credit; the actual value is `{ "stream_start", "content", "stream_end", "error" }` (`content` as UTF-8). |
| `upload` | `{ "folder", "name", "content" }`: an `upload` that streams `content` correctly; the actual value is `{ "upload_ready", "upload_result", "error" }`. |
| `expect` | Pattern for the actual value. |
| `expect_unsolicited` | Pattern for the next unsolicited agent message of that `type` (for example `changes_available`). |
| `expect_file` | `{ "path", "content"? }`: the file exists in the share afterwards. |
| `expect_no_file` | Path: no such file is in the share afterwards. |
| `capture` | `{ "variable": "dotted.path" }`: store part of the actual value for later steps. |

`share_id` defaults to the fixture's share in `download` and `upload`.

## Patterns

| Pattern | Matches |
|---|---|
| literal | Equal value (numbers compare numerically). |
| `{ … }` | An object with at least these keys, each matching; extra keys are allowed so the protocol can grow. |
| `[ … ]` | An array of exactly these elements, in order. |
| `"$any"`, `"$present"` | Anything; anything but null. |
| `"$absent"` | Missing or null (as an object value: the key may be missing). |
| `"$string"`, `"$number"`, `"$integer"`, `"$bool"`, `"$object"`, `"$array"` | A value of that JSON type. |
| `"$uuid"`, `"$sha256"`, `"$datetime"` | A UUID, 64 lowercase hex digits, an ISO-8601 date and time. |
| `"$regex:<re>"` | A string matching the regular expression. |
| `"$$text"` | The literal string `$text`. |
| `{ "$length": n }`, `{ "$min_length": n }` | An array with exactly / at least n elements. |
| `{ "$contains": [p, …] }` | An array in which each pattern matches some element. |
| `{ "$not_contains": [p, …] }` | An array in which no element matches any pattern. |
| `{ "$one_of": [p, …] }` | A value matching one of the patterns. |
| `{ "$gte": n }` | A number ≥ n. |

Strings may use variables: `"${share}"` is the share id, other names come from `capture`. A
string that is exactly one variable takes the variable's JSON type. Unknown keys, keywords or
variables are errors in the fixture, so a typo cannot silently skip a check.
