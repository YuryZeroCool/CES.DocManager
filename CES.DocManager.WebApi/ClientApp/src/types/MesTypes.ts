import {
  NoteFullContactInfo,
  NoteWithoutAct,
} from './mes/NotesWithoutActTypes';

export interface INotesState {
  mesError: string;
  requestStatus: string;
  mesPageType: string;
  actTypesFromFile: ActTypesFromFileResponse[];
  actDataFromFile: ActDataFromFileResponse;
  totalActSumm: string;
  deletedNoteId: number;
  vat: string;
  createdActId: number;
  actsList: ActsList[];
  vehicleReportList: VehicleReportRow[];
  selectedActId: number;
  deletedActId: number;
}

export interface ActTypesFromFileResponse {
  actType: string;
  season: string;
  fileName: string;
}

export interface ActDataFromFileResponse {
  actType: string;
  season: string;
  act: Act[];
}

export interface Act {
  type: string;
  works: Work[];
}

export interface Work {
  name: string;
  unit: string;
  price: number;
  count: string;
  totalSumm: number;
}

export interface UpdateActDataFromFileReq {
  workName: string;
  value: string;
  type: string;
}

export interface ActModalFormState {
  selectedNotes: NoteWithoutAct[];
  organization: string;
  car: string;
  driver: string | null;
  isSigned: boolean;
  actAdditionDate: Date | null;
  selectedContract: string | null;
}

export interface AddNewActReq {
  organization: string;
  vehicle: string;
  driver: string;
  actAdditionDate: string;
  actType: string;
  completedWorks: Work[];
  notesWithoutAct: NoteWithoutAct[];
  totalActSumm: number;
  vat: number;
  isSigned: boolean;
  contractId: number;
}

export interface UpdateActReq extends AddNewActReq {
  id: number;
}

export interface GetActsListReq {
  min: string;
  max: string;
  searchValue: string;
  filter: string;
  organizationType: string;
  onlyUnsigned: boolean;
}

export interface ActsList {
  id: number;
  actDateOfCreation: string;
  dateOfWorkCompletion: string;
  organization: string;
  payerAccountNumber: string;
  total: number;
  vat: number;
  driver: string;
  numberPlateOfCar: string;
  actType: string;
  works: Work[];
  notesWithoutAct: NoteFullContactInfo[];
  isSigned: boolean;
  contractNumber: string;
  contractId: number;
}

export interface VehicleReportRow {
  carNumber: string;
  waterCount: number;
  cleaning100: number;
  cleaning150: number;
  cleaning200: number;
  cleaning300: number;
  installationHours: number;
  mileageCount: number;
}

export interface ActsListRes {
  actsList: ActsList[];
  vehicleReportList: VehicleReportRow[];
}

export interface ActsHistoryParams {
  minDate: Date;
  maxDate: Date;
  filter: string;
  searchValue: string;
  organizationType: string;
  onlyUnsigned: boolean;
}
