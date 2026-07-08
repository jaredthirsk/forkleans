Recommended Order

  | Order | Proposal                | Priority | Rationale                                                       |
  |-------|-------------------------|----------|-----------------------------------------------------------------|
  | 1     | add-input-security      | HIGH     | Independent (no deps), blocks RCE - the most severe attack type |
  | 2     | add-ddos-protection     | HIGH     | Now benefits from auth context for per-user rate limits         |
  | 3     | add-security-operations | MEDIUM   | Benefits from both - logs auth events, extends sessions         |

