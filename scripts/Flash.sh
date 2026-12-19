set -eu
directory=$1
slot=$2
serial=$3
version=$4
shift 4
uefi_path=$1
uefi_size=$2
uefi_guid=$3
uefi_bytes=$4
uefi_hash=$5
shift 5
boot_path=$1
boot_size=$2
boot_guid=$3
boot_bytes=$4
boot_hash=$5
assert_device
for file in "$directory/uefi.img" "$directory/boot.img"; do
    test -f "$file"
    test ! -L "$file"
done
chown 0:0 "$directory" "$directory/uefi.img" "$directory/boot.img"
chmod 700 "$directory"
chmod 600 "$directory/uefi.img" "$directory/boot.img"
assert_image() {
    test "$2" -gt 0
    test "$2" -le "$3"
    test "$(stat -c %s "$1")" -eq "$2"
    actual_hash=$(sha256sum "$1")
    test "${actual_hash%% *}" = "$4"
}
write_image() {
    assert_device
    assert_target "$1" "$2" "$3" "$4"
    image="$directory/${1%_*}.img"
    dd if="$image" of="$2" bs=4M conv=notrunc,fsync
    sync
    cmp -s -n "$5" "$image" "$2"
    assert_target "$1" "$2" "$3" "$4"
    printf '已校验 %s\n' "$1"
}
assert_target "uefi_$slot" "$uefi_path" "$uefi_size" "$uefi_guid"
assert_target "boot_$slot" "$boot_path" "$boot_size" "$boot_guid"
assert_image "$directory/uefi.img" "$uefi_bytes" "$uefi_size" "$uefi_hash"
assert_image "$directory/boot.img" "$boot_bytes" "$boot_size" "$boot_hash"
test "$(head -c 8 "$directory/boot.img")" = 'ANDROID!'
write_image "uefi_$slot" "$uefi_path" "$uefi_size" "$uefi_guid" "$uefi_bytes"
write_image "boot_$slot" "$boot_path" "$boot_size" "$boot_guid" "$boot_bytes"
sync
printf 'FLASH_OK\n'
