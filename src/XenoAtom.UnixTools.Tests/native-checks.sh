#!/bin/sh
# Run only on a temporary working directory prepared by NativeFileSystemTests.
set -eu
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
base=$PWD
mkdir "$work/source"
cd "$work/source"
mkdir dir
printf 'hello' > dir/file
ln dir/file link
ln -s ./dir/file symlink
mkfifo pipe
yes abcdefghi | head -c 8213 > data
# Exercise both inline and shared extended attributes.
if command -v setfattr >/dev/null; then
    setfattr -n user.note -v example dir
    setfattr -n user.note -v example dir/file
    setfattr -n user.note -v example data
fi
find . -print | cpio --quiet -o -H newc > "$base/native.cpio"
tar --format=pax -cf "$base/native.tar" .
make_image() {
    image=$1
    shift
    mkfs.erofs --quiet -T1234567890 -L sample -U11111111-2222-3333-4444-555555555555 "$@" "$base/$image.erofs" .
}
cp "$base/mixed" mixed
make_image plain
make_image chunked --chunksize=4096
make_image lz4 -zlz4
make_image big -zlz4 -C16384
make_image full -zlz4 -Elegacy-compress
make_image deflate -zdeflate
if mkfs.erofs --help 2>&1 | grep -q zstd; then
    make_image zstd -zzstd
fi
cd "$work"
mkdir cpio
(cd cpio && cpio --quiet -id --no-absolute-filenames < "$base/managed.cpio")
check_tree() {
    cmp source/dir/file "$1/dir/file"
    cmp source/data "$1/data"
    test "$1/link" -ef "$1/dir/file"
    test "$(readlink "$1/symlink")" = dir/file
    test -p "$1/pipe"
}
check_tree cpio
mkdir tar
tar --no-same-owner -xf "$base/managed.tar" -C tar
check_tree tar
for image in "$base"/managed-*.erofs; do
    if [ "$image" = "$base/managed-Zstandard.erofs" ] && [ ! -f "$base/zstd.erofs" ]; then continue; fi
    echo "Validating $image"
    fsck.erofs --extract="$work/out" --no-preserve "$image"
    check_tree out
    cmp "$base/mixed" out/mixed
    test "$(cat 'out/many/299')" = 299
    rm -rf out
done
