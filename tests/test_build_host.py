import os
import tempfile
import unittest
import zipfile
from pathlib import Path

import build_host


class BuildHostTests(unittest.TestCase):
    def test_zip_entry_clamps_pre_1980_timestamps(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            source = root / 'notice.txt'
            source.write_text('license notice', encoding='utf-8')
            os.utime(source, (0, 0))
            archive_path = root / 'release.zip'
            with zipfile.ZipFile(archive_path, 'w', compression=zipfile.ZIP_DEFLATED) as archive:
                build_host.add_file_to_zip(archive, source, Path('app') / source.name)
            with zipfile.ZipFile(archive_path) as archive:
                item = archive.getinfo('app/notice.txt')
                self.assertGreaterEqual(item.date_time, (1980, 1, 1, 0, 0, 0))
                self.assertEqual(archive.read(item), b'license notice')


if __name__ == '__main__':
    unittest.main()
