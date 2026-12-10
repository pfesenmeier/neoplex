import Testing
@testable import NeoplexCore

struct GuiFontTests {
    @Test func parsesNameSizeAndStyle() {
        let font = GuiFont(parsing: "JetBrains_Mono:h14.5:b:i")
        #expect(font.entries == [GuiFont.Entry(name: "JetBrains Mono", size: 14.5, bold: true, italic: true)])
        #expect(font.size == 14.5)
    }

    @Test func commaSeparatedFallbacks() {
        let font = GuiFont(parsing: "Menlo:h13, Apple Color Emoji ,Symbols Nerd Font:h12")
        #expect(font.entries.map(\.name) == ["Menlo", "Apple Color Emoji", "Symbols Nerd Font"])
        #expect(font.entries.map(\.size) == [13, nil, 12])
        #expect(font.size == 13)
    }

    @Test func sizeComesFromTheFirstEntryThatHasOne() {
        #expect(GuiFont(parsing: "Menlo,Monaco:h11").size == 11)
    }

    @Test func emptyAndStarMeanTheDefault() {
        #expect(GuiFont(parsing: "").entries.isEmpty)
        #expect(GuiFont(parsing: "*").entries.isEmpty)
        #expect(GuiFont(parsing: " , ").entries.isEmpty)
    }

    @Test func spacesInNamesAreAllowedAsIs() {
        #expect(GuiFont(parsing: "SF Mono:h12").entries.first?.name == "SF Mono")
    }

    @Test func escapedCommasAndColonsStayInTheName() {
        let font = GuiFont(parsing: #"Odd\,Font\:Name:h10,Menlo"#)
        #expect(font.entries.map(\.name) == ["Odd,Font:Name", "Menlo"])
        #expect(font.entries.first?.size == 10)
    }

    @Test func ignoresBadSizesAndKeepsUnknownOptions() {
        let font = GuiFont(parsing: "Menlo:hbig:h0:w8:cANSI")
        #expect(font.entries.first?.size == nil)
        #expect(font.entries.first?.otherOptions == ["hbig", "h0", "w8", "cANSI"])
    }

    @Test func writesBackWhatItRead() {
        for value in ["JetBrains_Mono:h14.5:b:i", "Menlo:h13,Apple_Color_Emoji", "Menlo:h12:w8", #"Odd\,Font:h10"#] {
            #expect(GuiFont(parsing: value).optionValue == value)
        }
    }

    @Test func withSizeSetsEveryEntry() {
        let font = GuiFont(parsing: "Menlo:h13:b,Apple_Color_Emoji").withSize(15)
        #expect(font.optionValue == "Menlo:h15:b,Apple_Color_Emoji:h15")
    }

    @Test func sizesAreWrittenWithoutTrailingZeros() {
        #expect(GuiFont.format(14) == "14")
        #expect(GuiFont.format(14.5) == "14.5")
        #expect(GuiFont.format(13.25) == "13.25")
        #expect(GuiFont.format(13.333333) == "13.33")
    }

    @Test func modelReadsGuifontAndLinespaceFromOptionSet() {
        var m = Model()
        #expect(m.guifont.entries.isEmpty)
        #expect(m.linespace == 0)
        m.apply([.optionSet(name: "guifont", value: .string("Menlo:h15")), .optionSet(name: "linespace", value: .int(3))])
        #expect(m.guifont.size == 15)
        #expect(m.linespace == 3)
    }
}
