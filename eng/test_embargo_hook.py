from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest

HOOKS = Path(__file__).resolve().parent / "hooks"


def git(cwd, *arguments):
    return subprocess.run(
        ["git", "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", *arguments],
        cwd=cwd, capture_output=True, text=True,
    )


class EmbargoHookTests(unittest.TestCase):
    def test_a_clone_with_an_embargo_marker_cannot_push_and_one_without_can(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            remote, clone = root / "remote.git", root / "clone"
            self.assertEqual(git(root, "init", "--bare", str(remote)).returncode, 0)
            self.assertEqual(git(root, "init", "-b", "main", str(clone)).returncode, 0)
            git(clone, "config", "core.hooksPath", str(HOOKS))
            git(clone, "remote", "add", "origin", str(remote))
            (clone / "file").write_text("one\n", encoding="utf-8")
            git(clone, "add", "file")
            self.assertEqual(git(clone, "commit", "-m", "One").returncode, 0)
            self.assertEqual(git(clone, "push", "origin", "main").returncode, 0)

            marker = Path(git(clone, "rev-parse", "--absolute-git-dir").stdout.strip()) / "embargo"
            marker.write_text("GHSA-xxxx-xxxx-xxxx\n", encoding="utf-8")
            (clone / "file").write_text("two\n", encoding="utf-8")
            git(clone, "commit", "-am", "Two")
            refused = git(clone, "push", "origin", "main")
            self.assertNotEqual(refused.returncode, 0)
            self.assertIn("embargoed security fix", refused.stderr)
            self.assertNotEqual(git(remote, "rev-parse", "main").stdout, git(clone, "rev-parse", "main").stdout)

            worktree = root / "worktree"
            self.assertEqual(git(clone, "worktree", "add", "-b", "side", str(worktree)).returncode, 0)
            self.assertNotEqual(git(worktree, "push", "origin", "side").returncode, 0)

            fork = root / "claimgrind-ghsa-abcd-efgh-ijkl.git"
            self.assertEqual(git(root, "init", "--bare", str(fork)).returncode, 0)
            self.assertEqual(git(clone, "push", str(fork), "main").returncode, 0)
            lookalike = root / "claimgrind-ghsa-abcd.git"
            self.assertEqual(git(root, "init", "--bare", str(lookalike)).returncode, 0)
            self.assertNotEqual(git(clone, "push", str(lookalike), "main").returncode, 0)

            marker.unlink()
            self.assertEqual(git(clone, "push", "origin", "main").returncode, 0)


if __name__ == "__main__":
    unittest.main()
