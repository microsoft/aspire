import os
import re
import sys


def main():
    runners_per_os = os.environ["RUNNERS_PER_OS"]
    target_oses = os.environ["TARGET_OSES"]

    if not re.fullmatch(r"[1-9][0-9]*", runners_per_os):
        print("::error::RUNNERS_PER_OS must be a positive integer.")
        return 1

    selected_os_count = len(target_oses.split(","))
    if len(runners_per_os) > 3 or int(runners_per_os) * selected_os_count > 256:
        print("::error::The runner matrix cannot contain more than 256 jobs.")
        return 1

    return 0


if __name__ == "__main__":
    sys.exit(main())
