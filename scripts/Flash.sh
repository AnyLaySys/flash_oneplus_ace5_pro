set -eu
directory=$1
slot=$2
serial=$3
version=$4
boot_path=$5
boot_size=$6
boot_guid=$7
boot_bytes=$8
boot_hash=$9
image="$directory/boot.img"
assert_device
test -f "$image"
test ! -L "$image"
chown 0:0 "$directory" "$image"
chmod 700 "$directory"
chmod 600 "$image"
test "$boot_bytes" -gt 0
test "$boot_bytes" -le "$boot_size"
test "$(stat -c %s "$image")" -eq "$boot_bytes"
actual_hash=$(sha256sum "$image")
test "${actual_hash%% *}" = "$boot_hash"
test "$(head -c 8 "$image")" = 'ANDROID!'
assert_device
assert_target "boot_$slot" "$boot_path" "$boot_size" "$boot_guid"
dd if="$image" of="$boot_path" bs=4M conv=notrunc,fsync
sync
cmp -s -n "$boot_bytes" "$image" "$boot_path"
assert_target "boot_$slot" "$boot_path" "$boot_size" "$boot_guid"
if test -b /dev/block/by-name/esp; then
    read_partition esp
    esp=$(mktemp -d /data/local/tmp/esp.XXXXXXXX)
    trap 'rmdir "$esp"' EXIT
    mount -t vfat -o rw,nosuid,nodev,noexec "$path" "$esp"
    trap 'umount "$esp" && rmdir "$esp"' EXIT
    touch "$esp/EFR.once"
    umount "$esp"
    trap 'rmdir "$esp"' EXIT
fi
printf '已校验 boot_%s\nFLASH_OK\n' "$slot"
