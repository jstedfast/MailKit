# Security Policy

The MailKit team takes the security of our software products and services seriously.

If you believe you have found a security vulnerability in the MailKit repository, please report it to us as described below.

## Supported Versions

Due to the fact that the MailKit team is small (currently only myself), I can
only support security fixes for the latest version.

| Version | Supported          |
| ------- | ------------------ |
| 5.x     | :white_check_mark: |
| < 5.0   | :x:                |

## Reporting a Vulnerability

**Please do not report security vulnerabilities through public GitHub issues.**

Instead, please report them via a [Private Security Advisory](https://github.com/jstedfast/MailKit/security/advisories/new) submission.

For more information about the fields available and guidance on filling in the form, see
"[Creating a repository security advisory](https://docs.github.com/en/code-security/security-advisories/working-with-repository-security-advisories/creating-a-repository-security-advisory)"
and "[Best practices for writing repository security advisories.](https://docs.github.com/en/code-security/security-advisories/guidance-on-reporting-and-writing-information-about-vulnerabilities/best-practices-for-writing-repository-security-advisories)"

### Response Times

The growing volume of AI-assisted reports has increased the time we spend
reviewing submissions. We prioritize reports based on potential impact and
cannot guarantee a response within a specific timeframe.

If you haven't received an acknowledgment after a week, please follow up
by [email](mailto:jestedfa@microsoft.com?subject=MailKit%20Security%20Advisory)
with a link to your private report rather than submitting it again.

### What to Include

Please submit one report per root cause. If several inputs trigger the same
problem, include them in a single report. Tell us:

* **Where you reproduced it.** Include the MailKit and MimeKit versions, .NET
  runtime, operating system, and any non-default settings. Please check the
  latest supported release.
* **What the attacker controls.** For example, does the problem require a
  malicious server, a network attacker, or just someone who can send mail
  to the account? Describe any TLS or authentication requirements.
* **How to reproduce it.** Include the client calls, a minimal IMAP, POP3,
  or SMTP exchange or local test, and the expected and observed results.
  Remove credentials, authentication tokens, and private message content
  from logs before sharing them.
* **What the security impact is.** Explain how the behavior affects an
  application using MailKit. For a resource exhaustion report, include input
  sizes and measured time or memory use at several sizes, if safe to do so.

A protocol error or a disconnected client isn't by itself evidence of a
vulnerability. Explain what goes wrong for the caller. If you're unsure
whether the impact is security-sensitive, report it privately.

### Automated and AI-Assisted Reports

We welcome findings from fuzzers, scanners, and AI tools. Please verify
the findings yourself before submitting them. We may close bulk reports
or unverified tool output without investigating each claim. If reproducing
the issue would be unsafe, explain why and include the evidence you have.

## Preferred Languages

All communications should be in English.
