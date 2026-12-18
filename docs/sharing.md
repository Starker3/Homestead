# Linking households

Homestead has no links between households. Each household is one main account and its
profiles.

- Opening an account or profile in another household is refused with `401`, whatever PIN is
  sent and whatever network you're on.
- An older configuration or export that has link data still loads; the link data is left out.

Why: the rule is that only the main account opens profiles, and only its own. See
[Security](security.md).
