"""Write a Markdown summary of a JUnit XML report for the GitHub job page.

Usage: python3 junit-summary.py <title> <junit.xml>

Prints passed, failed, skipped and total counts and names each failed test.
Output goes to stdout; the workflow appends it to $GITHUB_STEP_SUMMARY.
A missing or unreadable report is reported in the summary, not as an error:
the step that should have written it has already failed the job.
"""

import sys
import xml.etree.ElementTree as ET


def md(text):
    """Keep a test name on one line and stop it from opening Markdown markup."""
    text = " ".join((text or "").split())
    for ch in "\\`*_[]<>|":
        text = text.replace(ch, "\\" + ch)
    return text


def main(title, path):
    print(f"### {title}\n")
    try:
        root = ET.parse(path).getroot()
    except (OSError, ET.ParseError) as exc:
        print(f"No test results: could not read `{path}` ({exc}).\n")
        return

    total = failed = skipped = 0
    failures = []
    for case in root.iter("testcase"):
        total += 1
        problem = case.find("failure")
        if problem is None:
            problem = case.find("error")
        if problem is not None:
            failed += 1
            message = (problem.get("message") or problem.text or "").strip()
            first_line = message.splitlines()[0] if message else ""
            failures.append((case.get("classname", ""), case.get("name", ""), first_line))
        elif case.find("skipped") is not None:
            skipped += 1
    passed = total - failed - skipped

    status = "failed" if failed else "passed"
    print(f"**{status}**: {passed} passed, {failed} failed, {skipped} skipped, {total} total\n")
    if failures:
        print("Failed tests:\n")
        for classname, name, message in failures:
            line = f"- `{classname}` › {md(name)}"
            if message:
                line += f" — {md(message[:300])}"
            print(line)
        print()


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit("usage: junit-summary.py <title> <junit.xml>")
    main(sys.argv[1], sys.argv[2])
