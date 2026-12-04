import json
import os
import re
import shlex
import sys


ALLOWED_OPTIONS = {
    "--filter-class",
    "--filter-method",
    "--filter-namespace",
    "--filter-not-class",
    "--filter-not-method",
    "--filter-not-namespace",
    "--filter-not-trait",
    "--filter-trait",
}
SAFE_FILTER_VALUE = re.compile(r"[A-Za-z0-9_.*?=:-]+\Z")


def main():
    try:
        arguments = shlex.split(os.environ["TEST_FILTER"])
    except ValueError:
        print("::error::TEST_FILTER must contain valid quoted arguments.")
        return 1

    if not arguments or len(arguments) % 2:
        print("::error::TEST_FILTER must contain one or more filter option/value pairs.")
        return 1

    for option, value in zip(arguments[::2], arguments[1::2]):
        if option not in ALLOWED_OPTIONS or not SAFE_FILTER_VALUE.fullmatch(value):
            print("::error::TEST_FILTER contains an unsupported option or unsafe value.")
            return 1

    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        print("filter_args=" + json.dumps(arguments), file=output)
    return 0


if __name__ == "__main__":
    sys.exit(main())
