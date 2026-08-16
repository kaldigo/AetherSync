namespace Lifestream.Enums;

public enum TerritoryTypeIdHousing
{
    None = -1,
    
    // Mist (Limsa Lominsa)
    Mist = 339,
    MistSmall = 282,
    MistMedium = 283,
    MistLarge = 284,
    MistFCRoom = 384,
    MistFCWorkshop = 423,
    MistApartment = 608,
    
    // Lavender Beds (Gridania)
    Lavender = 340,
    LavenderSmall = 342,
    LavenderMedium = 343,
    LavenderLarge = 344,
    LavenderFCRoom = 385,
    LavenderFCWorkshop = 425,
    LavenderApartment = 609,
    
    // Goblet (Ul'dah)
    Goblet = 341,
    GobletSmall = 345,
    GobletMedium = 346,
    GobletLarge = 347,
    GobletFCRoom = 386,
    GobletFCWorkshop = 424,
    GobletApartment = 610,
    
    // Shirogane (Kugane)
    Shirogane = 641,
    ShiroganeSmall = 649,
    ShiroganeMedium = 650,
    ShiroganeLarge = 651,
    ShiroganeFCRoom = 652,
    ShiroganeFCWorkshop = 653,
    ShiroganeApartment = 655,
    
    // Empyreum (Ishgard)
    Empyream = 979,
    EmpyreamSmall = 980,
    EmpyreamMedium = 981,
    EmpyreamLarge = 982,
    EmpyreamFCRoom = 983,
    EmpyreamFCWorkshop = 984,
    EmpyreamApartment = 999,
}

public static class TerritoryTypeIdHousingExtensions
{
    extension(TerritoryTypeIdHousing territory)
    {
        /// <summary>
        /// Collapses detailed S/M/L, FC, apartment, etc., into the base residential district.
        /// </summary>
        public TerritoryTypeIdHousing GetResidentialDistrict()
            => territory switch
            {
                TerritoryTypeIdHousing.Mist
                    or TerritoryTypeIdHousing.MistSmall
                    or TerritoryTypeIdHousing.MistMedium
                    or TerritoryTypeIdHousing.MistLarge
                    or TerritoryTypeIdHousing.MistFCRoom
                    or TerritoryTypeIdHousing.MistFCWorkshop
                    or TerritoryTypeIdHousing.MistApartment
                    => TerritoryTypeIdHousing.Mist,
                TerritoryTypeIdHousing.Lavender
                    or TerritoryTypeIdHousing.LavenderSmall
                    or TerritoryTypeIdHousing.LavenderMedium
                    or TerritoryTypeIdHousing.LavenderLarge
                    or TerritoryTypeIdHousing.LavenderFCRoom
                    or TerritoryTypeIdHousing.LavenderFCWorkshop
                    or TerritoryTypeIdHousing.LavenderApartment
                    => TerritoryTypeIdHousing.Lavender,
                TerritoryTypeIdHousing.Goblet
                    or TerritoryTypeIdHousing.GobletSmall
                    or TerritoryTypeIdHousing.GobletMedium
                    or TerritoryTypeIdHousing.GobletLarge
                    or TerritoryTypeIdHousing.GobletFCRoom
                    or TerritoryTypeIdHousing.GobletFCWorkshop
                    or TerritoryTypeIdHousing.GobletApartment
                    => TerritoryTypeIdHousing.Goblet,
                TerritoryTypeIdHousing.Shirogane
                    or TerritoryTypeIdHousing.ShiroganeSmall
                    or TerritoryTypeIdHousing.ShiroganeMedium
                    or TerritoryTypeIdHousing.ShiroganeLarge
                    or TerritoryTypeIdHousing.ShiroganeFCRoom
                    or TerritoryTypeIdHousing.ShiroganeFCWorkshop
                    or TerritoryTypeIdHousing.ShiroganeApartment
                    => TerritoryTypeIdHousing.Shirogane,
                TerritoryTypeIdHousing.Empyream
                    or TerritoryTypeIdHousing.EmpyreamSmall
                    or TerritoryTypeIdHousing.EmpyreamMedium
                    or TerritoryTypeIdHousing.EmpyreamLarge
                    or TerritoryTypeIdHousing.EmpyreamFCRoom
                    or TerritoryTypeIdHousing.EmpyreamFCWorkshop
                    or TerritoryTypeIdHousing.EmpyreamApartment
                    => TerritoryTypeIdHousing.Empyream,
                _ => TerritoryTypeIdHousing.None,
            };

        public bool IsBaseResidentialDistrict()
            => territory != TerritoryTypeIdHousing.None
               && territory.GetResidentialDistrict() == territory;
    }
}
