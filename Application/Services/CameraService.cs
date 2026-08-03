using System.Collections.Generic;
using System.Threading.Tasks;
using RTSP.Domain.Entities;
using RTSP.Domain.Interfaces;

namespace RTSP.Application.Services;

public class CameraService
{
    private readonly ICameraRepository _repository;

    public CameraService(ICameraRepository repository)
    {
        _repository = repository;
    }

    public Task<IEnumerable<Camera>> GetCamerasAsync() => _repository.GetAllAsync();
    public Task<Camera> AddCameraAsync(Camera camera) => _repository.AddAsync(camera);
    public Task UpdateCameraAsync(Camera camera) => _repository.UpdateAsync(camera);
    public Task DeleteCameraAsync(int id) => _repository.DeleteAsync(id);
}
