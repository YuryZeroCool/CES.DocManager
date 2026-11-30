using CES.Domain.Models.Request.Mes.Acts;

namespace CES.Domain.Models.Response.Act
{
    public class GetActsResponse
    {
        public List<Act> ActsList { get; set; } = new();

        public List<VehicleReportRow> VehicleReportList { get; set; } = new();
    }

    public class VehicleReportRow
    {
        public string CarNumber { get; set; } = string.Empty;

        public decimal WaterCount { get; set; }

        public decimal Cleaning100 { get; set; }

        public decimal Cleaning150 { get; set; }

        public decimal Cleaning200 { get; set; }

        public decimal Cleaning300 { get; set; }

        public decimal InstallationHours { get; set; }

        public decimal MileageCount { get; set; }
    }

    public class Act
    {
        public int Id { get; set; }

        public string ActDateOfCreation { get; set; } = string.Empty;

        public string DateOfWorkCompletion { get; set; } = string.Empty;

        public string Organization { get; set; } = string.Empty;

        public string PayerAccountNumber { get; set; } = string.Empty;

        public decimal Total { get; set; }

        public string NumberPlateOfCar { get; set; } = string.Empty;

        public decimal Vat { get; set; }

        public string ActType { get; set; } = string.Empty;

        public string Driver { get; set; } = string.Empty;

        public List<Work>? Works { get; set; }

        public List<FullNoteData>? NotesWithoutAct { get; set; }

        public string ContractNumber {  get; set; } = string.Empty;

        public int ContractId { get; set; }

        public bool IsSigned { get; set; } = false;
    }
}
