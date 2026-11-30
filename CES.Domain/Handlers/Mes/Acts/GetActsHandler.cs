using AutoMapper;
using CES.Domain.Models.Request.Mes.Acts;
using CES.Domain.Models.Response.Act;
using CES.Domain.Services;
using CES.Infra;
using CES.Infra.Models.Mes;
using MediatR;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace CES.Domain.Handlers.Mes.Acts
{
    public class GetActsHandler : IRequestHandler<GetActsRequest, GetActsResponse>
    {
        private readonly DocMangerContext _ctx;

        private readonly IMapper _mapper;
        public GetActsHandler(DocMangerContext ctx, IMapper mapper)
        {
            _ctx = ctx;
            _mapper = mapper;
        }

        public async Task<GetActsResponse> Handle(GetActsRequest request, CancellationToken cancellationToken)
        {
            if (_ctx is not null
                && _ctx.Act is not null
                && request is not null
                )
            {
                IQueryable<ActEntity> query = _ctx.Act
                    .Include(x => x.Contract)
                    .ThenInclude(x => x!.Organization)
                    .ThenInclude(x => x!.OrganizationType)
                    .Include(x => x.NumberPlateOfCar)
                    .Include(x => x.ActType)
                    .Include(x => x.Employee);

                if (!string.IsNullOrEmpty(request.OrganizationType))
                {
                    query = query.Where(x => x.Contract != null &&
                                             x.Contract.Organization != null &&
                                             x.Contract.Organization.OrganizationType != null &&
                                             x.Contract.Organization.OrganizationType.Name == request.OrganizationType.Trim());
                }

                if (request.OnlyUnsigned)
                {
                    query = query.Where(x => x.IsSigned == false);
                }

                query = request.Filter switch
                {
                    "organization" => query.Where(x => x.Contract != null &&
                                                       x.Contract.Organization != null &&
                                                       x.Contract.Organization.Name.ToUpper().Trim().Contains(request.SearchValue.ToUpper().Trim())),
                    "contractNumber" => query.Where(x => x.Contract != null &&
                                                     x.Contract.ContractNumber.ToUpper().Trim().Contains(request.SearchValue.ToUpper().Trim())),
                    "employee" => query.Where(x => x.Employee != null &&
                                                   (x.Employee.LastName + x.Employee.FirstName).ToUpper().Trim().Contains(request.SearchValue.ToUpper().Trim())),
                    "numberPlateOfCar" => query.Where(x => x.NumberPlateOfCar != null &&
                                                           x.NumberPlateOfCar.Number != null &&
                                                           x.NumberPlateOfCar.Number.ToUpper().Trim().Contains(request.SearchValue.ToUpper().Trim())),
                    "street" => query.Include(x => x.Notes!).ThenInclude(p => p.Street)
                                     .Where(x => x.Notes != null &&
                                                x.Notes.Any(n => n.Street != null &&
                                                                n.Street.Name.ToUpper().Trim().Contains(request.SearchValue.ToUpper().Trim()))),
                    _ => query
                };

                query = query.Where(x => x.DateOfWorkCompletion.Date >= request.Min.Date && x.DateOfWorkCompletion.Date <= request.Max.Date);

                var acts = await query.ToListAsync(cancellationToken);

                if (acts.Count == 0)
                {
                    throw new System.Exception("Нет актов");
                }

                var actIds = acts.Select(x => x.Id).ToList();
                var notesByActId = await _ctx.NoteEntities!
                    .Include(p => p.Street)
                    .Include(p => p.HouseNumber)
                    .Include(p => p.Entrance)
                    .Where(x => x.ActId != null && actIds.Contains(x.ActId.Value))
                    .ToListAsync(cancellationToken);

                var notesLookup = notesByActId
                    .GroupBy(x => x.ActId!.Value)
                    .ToDictionary(x => x.Key, x => x.ToList());

                var data = new GetActsResponse
                {
                    ActsList = new List<Act>()
                };

                foreach (var act in acts)
                {
                    var actModel = _mapper.Map<Act>(act);
                    actModel.Works = string.IsNullOrWhiteSpace(act.WorkPerformAct)
                        ? new List<Work>()
                        : JsonSerializer.Deserialize<List<Work>>(act.WorkPerformAct);

                    if (notesLookup.TryGetValue(act.Id, out var notes))
                    {
                        actModel.NotesWithoutAct = _mapper.Map<List<FullNoteData>>(notes);
                    }

                    data.ActsList.Add(actModel);
                }

                data.ActsList = data.ActsList
                    .OrderBy(p => p.DateOfWorkCompletion)
                    .ThenBy(p => p.Organization)
                    .ToList();

                data.VehicleReportList = VehicleReportAggregator.Build(
                    data.ActsList.Select(act => (act.NumberPlateOfCar, act.Works)));

                return data;
            }
            throw new NotImplementedException();
        }
    }
}
