#!/bin/sh
# Bau unter Linux/Mono (nur für die automatischen Tests)
set -e
REFS="-r:System.Windows.Forms.dll -r:System.Drawing.dll -r:System.Net.Http.dll -r:System.Xml.dll -r:Accessibility.dll"
mcs -langversion:5 -nowarn:1591 -target:winexe -out:Feedy.exe $REFS src/*.cs
mcs -langversion:5 -nowarn:1591 -target:exe -main:Feedy.Tests.TestMain -out:FeedyTests.exe $REFS src/*.cs tests/*.cs
