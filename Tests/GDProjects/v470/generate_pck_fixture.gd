extends SceneTree

const ZERO_AES256_KEY := "0000000000000000000000000000000000000000000000000000000000000000"

func _initialize() -> void:
	var output_path := OS.get_environment("GODOT_PCK_FIXTURE_OUTPUT")
	if output_path.is_empty():
		_fail("環境變數 GODOT_PCK_FIXTURE_OUTPUT 未設定。")
		return

	var output_directory := output_path.get_base_dir()
	var directory_error := DirAccess.make_dir_recursive_absolute(output_directory)
	if directory_error != OK and directory_error != ERR_ALREADY_EXISTS:
		_fail("無法建立 PCK 輸出資料夾，錯誤碼：%d" % directory_error)
		return

	var packer := PCKPacker.new()
	var error := packer.pck_start(output_path, 16, ZERO_AES256_KEY, false)
	if error != OK:
		_fail("Godot PCKPacker.pck_start 失敗，錯誤碼：%d" % error)
		return

	var text_payload := "Godot 4.7 Engine-generated PCK fixture.\nUTF-8 payload.\n".to_utf8_buffer()
	var unicode_payload := "繁體中文路徑與內容測試。\n".to_utf8_buffer()
	var binary_payload := PackedByteArray()
	for index in range(257):
		binary_payload.append((index * 37 + 11) % 256)

	var files := [
		{"path": "root.txt", "data": text_payload},
		{"path": "nested/data.bin", "data": binary_payload},
		{"path": "nested/empty.bin", "data": PackedByteArray()},
		{"path": "unicode/繁體中文.txt", "data": unicode_payload},
	]

	for item in files:
		error = packer.add_file_from_buffer(item.path, item.data, false)
		if error != OK:
			_fail("Godot PCKPacker.add_file_from_buffer 失敗：%s（錯誤碼：%d）" % [item.path, error])
			return

	error = packer.flush(false)
	if error != OK:
		_fail("Godot PCKPacker.flush 失敗，錯誤碼：%d" % error)
		return

	if not FileAccess.file_exists(output_path):
		_fail("Godot PCKPacker 沒有產生輸出檔案：%s" % output_path)
		return

	var output_file := FileAccess.open(output_path, FileAccess.READ)
	if output_file == null or output_file.get_length() <= 0:
		_fail("Godot PCKPacker 產生的輸出檔案是空的或無法讀取。")
		return

	print("Godot 4.7 engine PCK fixture generated: %s (%d bytes)" % [output_path, output_file.get_length()])
	quit(0)


func _fail(message: String) -> void:
	push_error(message)
	quit(1)
