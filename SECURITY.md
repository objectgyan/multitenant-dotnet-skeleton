# Security

This is a reference skeleton. If you find a way for one tenant to read, write or influence another tenant's data, please report it privately through GitHub's "Report a vulnerability" (Security tab) rather than in a public issue.

A good report names the isolation checkpoint it gets past (README, "Fifteen isolation checkpoints") and, if you can, includes a failing test in the style of `tests/Skeleton.Integration.Tests/CrossTenant`.

Everything in this repository is synthetic: fictional shops on `example.com` domains, phone numbers in the 555 range. No real tenant, customer or secret is in the code, the tests, the evals or the history, and gitleaks checks every push.
