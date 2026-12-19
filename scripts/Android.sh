set -o pipefail
read_disk() {
    userdata=$(readlink -f /dev/block/by-name/userdata)
    sys=$(readlink -f "/sys/class/block/${userdata##*/}")
    test -f "$sys/partition"
    diskpath=${sys%/*}
    disk="/dev/block/${diskpath##*/}"
    sector=$(cat "$diskpath/queue/logical_block_size")
    test "$sector" = 4096
    signature=$(dd if="$disk" bs=1 skip="$sector" count=8 2>/dev/null)
    test "$signature" = 'EFI PART'
    guid=$(gpt_field 56)
}
gpt_field() {
    dd if="$disk" bs=1 skip="$((sector + $1))" count=16 2>/dev/null | base64 | tr -d '\r\n'
}
read_partition() {
    path=$(readlink -f "/dev/block/by-name/$1")
    test -b "$path"
    sys="/sys/class/block/${path##*/}"
    test -f "$sys/partition"
    test "$(sed -n 's/^PARTNAME=//p' "$sys/uevent")" = "$1"
    uuid=$(sed -n 's/^PARTUUID=//p' "$sys/uevent")
    sectors=$(cat "$sys/size")
}
assert_target() {
    read_partition "$1"
    test "$path" = "$2"
    test "$uuid" = "$4"
    test "$(blockdev --getsize64 "$path")" -eq "$3"
    test "$((sectors * 512))" -eq "$3"
}
assert_device() {
    test "$(id -u)" = 0
    case "$slot" in a|b) ;; *) exit 1 ;; esac
    case "$directory" in /data/local/tmp/flash.????????) ;; *) exit 1 ;; esac
    test -d "$directory"
    test ! -L "$directory"
    test "$(getprop ro.product.model)" = PKR110
    test "$(getprop ro.product.brand)" = OnePlus
    test "$(getprop ro.product.manufacturer)" = OnePlus
    test "$(getprop ro.boot.slot_suffix)" = "_$slot"
    test "$(getprop ro.boot.flash.locked)" = 0
    test "$(getprop ro.boot.vbmeta.device_state)" = unlocked
    actual_serial=$(getprop ro.serialno)
    test -n "$actual_serial" || actual_serial=$(getprop ro.boot.serialno)
    test "$actual_serial" = "$serial"
    test "$(getprop ro.build.display.id)" = "$version" ||
        test "$(getprop ro.build.display.id.show)" = "$version" ||
        test "$(getprop ro.build.version.ota)" = "$version"
}
