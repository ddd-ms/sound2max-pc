Set fso = CreateObject("Scripting.FileSystemObject")
dir = fso.GetParentFolderName(WScript.ScriptFullName)
exe = dir & "\Sound2Max.exe"
Set shell = CreateObject("WScript.Shell")
shell.CurrentDirectory = dir
If fso.FileExists(exe) Then
    shell.Run """" & exe & """ --tray", 0, False
Else
    pythonw = dir & "\.venv\Scripts\pythonw.exe"
    script = dir & "\bridge.py"
    shell.Run """" & pythonw & """ """ & script & """ --tray", 0, False
End If
