Option Explicit

Dim fso, sh, repo, local, widget, command, debug, argument
Set fso = CreateObject("Scripting.FileSystemObject")
Set sh = CreateObject("WScript.Shell")
repo = fso.GetParentFolderName(WScript.ScriptFullName)
local = sh.ExpandEnvironmentStrings("%LOCALAPPDATA%")

widget = local & "\Programs\GlassWeather.Native\GlassWeather.Widget.exe"
If Not fso.FileExists(widget) Then widget = repo & "\native\dist\GlassWeather\GlassWeather.Widget.exe"
If Not fso.FileExists(widget) Then widget = repo & "\native\src\GlassWeather.Widget\bin\Release\net10.0-windows\GlassWeather.Widget.exe"
If Not fso.FileExists(widget) Then
    WScript.Echo "Glass Weather Native was not found. Build it with npm run pack."
    WScript.Quit 1
End If

debug = False
For Each argument In WScript.Arguments
    If argument = "--debug" Then debug = True
Next

sh.CurrentDirectory = fso.GetParentFolderName(widget)
command = Quote(widget)
If debug Then
    command = command & " --preview " & Quote("--profile=" & sh.ExpandEnvironmentStrings("%TEMP%") & "\glass-weather-debug") _
        & " " & Quote("--shot=" & repo & "\debug\native")
    WScript.Quit sh.Run(command, 0, True)
End If

For Each argument In WScript.Arguments
    command = command & " " & Quote(argument)
Next
WScript.Quit sh.Run(command, 1, False)

Function Quote(value)
    Dim suffix
    suffix = ""
    Do While Right(value, 1) = "\"
        value = Left(value, Len(value) - 1)
        suffix = suffix & "\\"
    Loop
    Quote = Chr(34) & Replace(value, Chr(34), "\" & Chr(34)) & suffix & Chr(34)
End Function
