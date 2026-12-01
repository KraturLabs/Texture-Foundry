namespace FFXITextureLab;

internal sealed record ZoneRegion(string Name, IReadOnlyList<string> Zones);
internal sealed record WorldArea(string Name, IReadOnlyList<ZoneRegion> Regions);

internal static class VanaDielZoneDirectory
{
    private static ZoneRegion Region(string name, params string[] zones) => new(name, zones);

    public static IReadOnlyList<WorldArea> Areas { get; } =
    [
        new("Cities & city-state regions",
        [
            Region("Kingdom of San d'Oria", "Southern San d'Oria", "Northern San d'Oria", "Port San d'Oria", "Chateau d'Oraguille"),
            Region("Republic of Bastok", "Bastok Mines", "Bastok Markets", "Port Bastok", "Metalworks"),
            Region("Federation of Windurst", "Windurst Waters", "Windurst Walls", "Port Windurst", "Windurst Woods", "Heavens Tower"),
            Region("Grand Duchy of Jeuno", "Ru'Lude Gardens", "Upper Jeuno", "Lower Jeuno", "Port Jeuno"),
            Region("Tavnazian Marquisate", "Tavnazian Safehold"),
            Region("West Aht Urhgan", "Al Zahbi", "Aht Urhgan Whitegate", "Bhaflau Thickets", "The Colosseum"),
            Region("Sacred City of Adoulin", "Western Adoulin", "Eastern Adoulin", "Rala Waterways", "Rala Waterways (U)", "Silver Knife", "Celennia Memorial Library"),
        ]),
        new("Middle Lands & nearby islands",
        [
            Region("Ronfaure", "West Ronfaure", "East Ronfaure", "Horlais Peak", "Ghelsba Outpost", "Fort Ghelsba", "Yughott Grotto", "Bostaunieux Oubliette", "King Ranperre's Tomb"),
            Region("Zulkheim", "La Theine Plateau", "Valkurm Dunes", "Konschtat Highlands", "Ordelle's Caves", "Gusgen Mines", "Selbina"),
            Region("Norvallen", "Phanauet Channel", "Carpenters' Landing", "Jugner Forest", "Batallia Downs", "Davoi", "Monastic Cavern", "The Eldieme Necropolis"),
            Region("Gustaberg", "North Gustaberg", "South Gustaberg", "Palborough Mines", "Waughroon Shrine", "Zeruhn Mines", "Korroloka Tunnel", "Dangruf Wadi"),
            Region("Derfland", "Pashhow Marshlands", "Rolanberry Fields", "Beadeaux", "Qulun Dome", "Crawlers' Nest"),
            Region("Sarutabaruta", "Chocobo Circuit", "West Sarutabaruta", "East Sarutabaruta", "Giddeus", "Balga's Dais", "Toraimarai Canal", "Full Moon Fountain", "Inner Horutoto Ruins", "Outer Horutoto Ruins"),
            Region("Kolshushu", "Manaclipper", "Bibiki Bay", "Tahrongi Canyon", "Buburimu Peninsula", "Maze of Shakhrami", "Labyrinth of Onzozo", "Mhaura"),
            Region("Aragoneu", "Attohwa Chasm", "Boneyard Gully", "Meriphataud Mountains", "Sauromugue Champaign", "Castle Oztroja", "Altar Room", "Garlaige Citadel"),
            Region("Fauregandi", "Pso'Xja", "The Shrouded Maw", "Beaucedine Glacier", "Ranguemont Pass", "Cloister of Frost", "Fei'Yin", "Qu'Bia Arena"),
            Region("Valdeaunia", "Uleguerand Range", "Bearclaw Pinnacle", "Xarcabard", "Castle Zvahl Baileys", "Castle Zvahl Keep", "Throne Room"),
            Region("Qufim", "Qufim Island", "Behemoth's Dominion", "Middle Delkfutt's Tower", "Upper Delkfutt's Tower", "Stellar Fulcrum", "Lower Delkfutt's Tower"),
            Region("Li'Telor", "The Sanctuary of Zi'Tah", "Ro'Maeve", "The Boyahda Tree", "Dragon's Aery", "Cloister of Storms", "Hall of the Gods"),
            Region("Kuzotz", "Eastern Altepa Desert", "Western Altepa Desert", "Chamber of Oracles", "Quicksand Caves", "Cloister of Tremors", "Rabao"),
            Region("Vollbow", "Cape Teriggan", "Valley of Sorrows", "Kuftal Tunnel", "Cloister of Gales", "Gustav Tunnel"),
            Region("Elshimo Lowlands", "Yuhtunga Jungle", "Sea Serpent Grotto", "Kazham", "Norg"),
            Region("Elshimo Uplands", "Yhoator Jungle", "Temple of Uggalepih", "Den of Rancor", "Sacrificial Chamber", "Ifrit's Cauldron", "Cloister of Flames", "Cloister of Tides"),
            Region("Tu'Lia", "Ru'Aun Gardens", "Ve'Lugannon Palace", "The Shrine of Ru'Avitau", "La'Loff Amphitheater", "The Celestial Nexus"),
            Region("Movalpolos", "Oldton Movalpolos", "Newton Movalpolos", "Mine Shaft #2716"),
            Region("Tavnazian Archipelago", "Lufaise Meadows", "Misareaux Coast", "Phomiuna Aqueducts", "Sacrarium", "Riverne - Site #B01", "Riverne - Site #A01", "Monarch Linn", "Sealion's Den"),
        ]),
        new("Promathia realms",
        [
            Region("Promyvion", "Hall of Transference", "Promyvion - Holla", "Spire of Holla", "Promyvion - Dem", "Spire of Dem", "Promyvion - Mea", "Spire of Mea", "Promyvion - Vahzl", "Spire of Vahzl"),
            Region("Lumoria", "Al'Taieu", "Grand Palace of Hu'Xzoi", "The Garden of Ru'Hmet", "Empyreal Paradox"),
            Region("Limbus", "Temenos", "Apollyon"),
        ]),
        new("Aradjiah continent",
        [
            Region("Western Aradjiah", "Silver Sea route to Nashmau", "Silver Sea route to Al Zahbi"),
            Region("Mamool Ja Savagelands", "Wajaom Woodlands", "Mamook", "Mamool Ja Training Grounds", "Jade Sepulcher", "Aydeewa Subterrane"),
            Region("Halvung Territory", "Mount Zhayolm", "Halvung", "Lebros Cavern", "Navukgo Execution Chamber"),
            Region("Arrapago Islands", "Nashmau", "Arrapago Reef", "Ilrusi Atoll", "Periqia", "Talacca Cove", "The Ashu Talif", "Leujaoam Sanctum", "Hazhalm Testing Grounds", "Caedarva Mire"),
            Region("Ruins of Alzadaal", "Alzadaal Undersea Ruins", "Zhayolm Remnants", "Arrapago Remnants", "Bhaflau Remnants", "Silver Sea Remnants", "Nyzul Isle"),
        ]),
        new("Shadowreign",
        [
            Region("Ronfaure Front", "Southern San d'Oria (S)", "East Ronfaure (S)", "Everbloom Hollow"),
            Region("Norvallen Front", "Jugner Forest (S)", "Batallia Downs (S)", "The Eldieme Necropolis (S)"),
            Region("Gustaberg Front", "Bastok Markets (S)", "North Gustaberg (S)", "Grauberg (S)", "Ruhotz Silvermines"),
            Region("Derfland Front", "Vunkerl Inlet (S)", "Pashhow Marshlands (S)", "Rolanberry Fields (S)", "Crawlers' Nest (S)"),
            Region("Sarutabaruta Front", "Windurst Waters (S)", "West Sarutabaruta (S)", "Fort Karugo-Narugo (S)", "Ghoyu's Reverie"),
            Region("Aragoneu Front", "Meriphataud Mountains (S)", "Sauromugue Champaign (S)", "Garlaige Citadel (S)"),
            Region("Fauregandi Front", "Beaucedine Glacier (S)"),
            Region("Valdeaunia Front", "Xarcabard (S)"),
            Region("Orcish Hosts", "La Vaule (S)"),
            Region("Quadav Shieldwarriors", "Beadeaux (S)"),
            Region("Yagudo Theomilitary", "Castle Oztroja (S)"),
            Region("Dark Kindred", "Castle Zvahl Baileys (S)", "Castle Zvahl Keep (S)", "Throne Room (S)", "Throne Room (V)"),
        ]),
        new("Abyssea",
        [
            Region("Abyssea", "Abyssea - Konschtat", "Abyssea - Tahrongi", "Abyssea - La Theine", "Abyssea - Attohwa", "Abyssea - Misareaux", "Abyssea - Vunkerl", "Abyssea - Altepa", "Abyssea - Uleguerand", "Abyssea - Grauberg", "Abyssea - Empyreal Paradox"),
        ]),
        new("Ulbuka continent",
        [
            Region("Adoulin Isles", "Mog Garden", "Feretory"),
            Region("East Ulbuka Territory", "Yahse Hunting Grounds", "Ceizak Battlegrounds", "Foret de Hennetiel", "Yorcia Weald", "Yorcia Weald (U)", "Morimar Basalt Fields", "Marjami Ravine", "Kamihr Drifts", "Sih Gates", "Moh Gates", "Cirdas Caverns", "Cirdas Caverns (U)", "Dho Gates", "Woh Gates", "Leafallia", "Mount Kamihr"),
            Region("Ra'Kaznar", "Outer Ra'Kaznar (U2)", "Outer Ra'Kaznar (U3)", "Outer Ra'Kaznar", "Outer Ra'Kaznar (U1)", "Ra'Kaznar Inner Court", "Ra'Kaznar Turris"),
        ]),
        new("Other realms & battlefields",
        [
            Region("Dynamis", "Dynamis - Valkurm", "Dynamis - Buburimu", "Dynamis - Qufim", "Dynamis - Tavnazia", "Dynamis - Beaucedine", "Dynamis - Xarcabard", "Dynamis - San d'Oria", "Dynamis - Bastok", "Dynamis - Windurst", "Dynamis - Jeuno", "Dynamis - San d'Oria (D)", "Dynamis - Bastok (D)", "Dynamis - Windurst (D)", "Dynamis - Jeuno (D)"),
            Region("The Threshold", "Walk of Echoes", "Provenance", "Walk of Echoes (P2)", "Desuetia - Empyreal Paradox", "Walk of Echoes (P1)"),
            Region("Abdhaljs", "Diorama Abdhaljs-Ghelsba", "Abdhaljs Isle-Purgonorgo", "Maquette Abdhaljs-Legion A", "Maquette Abdhaljs-Legion B"),
            Region("Escha", "Escha - Zi'Tah", "Escha - Ru'Aun"),
            Region("The Far East", "Reisenjima", "Reisenjima Henge", "Reisenjima Sanctorium"),
            Region("Valhalla", "Gwora - Corridor", "Gwora - Throne Room"),
            Region("Mordion", "Mordion Gaol"),
        ]),
        new("Air, sea & ferry routes",
        [
            Region("Gugru Blue", "Open sea route to Al Zahbi", "Open sea route to Mhaura"),
            Region("Bastore Sea", "Ship bound for Selbina", "Ship bound for Mhaura"),
            Region("Quon airships", "San d'Oria-Jeuno Airship", "Bastok-Jeuno Airship"),
            Region("Mindartia airship", "Windurst-Jeuno Airship"),
            Region("Elshimo airship", "Kazham-Jeuno Airship"),
        ]),
    ];
}
